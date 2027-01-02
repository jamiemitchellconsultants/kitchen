import { describe, expect, it } from 'vitest'
import sampleOptions from '../../samples/options.json'
import sampleRoom from '../../samples/room.json'
import { catalogue, makePlacement } from './catalogue'
import { figuresFor, findProblems, priceOf } from './checks'
import { clearZone, footprint, outsideBy, overlapDepth, unitsAt, wallsOf } from './geometry'
import { defaultFinishes, frontsOf, hingeOf, type DesignOption, type Placement, type Product, type Room } from './model'
import { mistAt } from './mist'
import { bySection, linkTo, type Note } from './notes'
import { guessItem, money, placeProduct, replaceWith } from './products'
import { snap } from './snap'
import { areaOf, aroundCircles, circlesIn, roundedCorners, roundedFront, type Circle } from './cutout'
import { dropBelow, needsWorktop } from './worktops'
import { bowlOf, drainerOf } from './sink'
import { splashbackPanels } from './splashback'

const room = sampleRoom as Room
const options = sampleOptions as DesignOption[]
const lShape: Room = {
  ...room, openings: [], services: [],
  corners: [{ x: 0, y: 0 }, { x: 4000, y: 0 }, { x: 4000, y: 2000 }, { x: 2000, y: 2000 }, { x: 2000, y: 4000 }, { x: 0, y: 4000 }],
}

const unit = (over: Partial<Placement> = {}): Placement =>
  ({ kind: 'base', model: 'doors', label: 'Unit', width: 600, depth: 600, height: 870, x: 1000, y: 300, elevation: 0, rotation: 0, ...over })
const add = (name: string, width: number, existing: Placement[] = []) =>
  makePlacement(catalogue.find(i => i.name === name)!, width, { x: 2000, y: 1500 }, existing, 2400)
const messages = (r: Room, ...ps: Placement[]) => findProblems(r, ps).map(p => p.message)

describe('geometry', () => {
  it('gives each wall the rotation of a unit standing against it', () => {
    expect(wallsOf(room).map(w => w.angle)).toEqual([0, 90, 180, 270])
  })

  it('measures overlap between turned units', () => {
    const a = footprint(unit({ x: 0, y: 0 }))
    expect(overlapDepth(a, footprint(unit({ x: 600, y: 0 })))).toBeCloseTo(0)
    expect(overlapDepth(a, footprint(unit({ x: 550, y: 0 })))).toBeCloseTo(50)
    // The bounding boxes overlap, but a unit turned 45 degrees past the corner doesn't touch.
    expect(overlapDepth(a, footprint(unit({ x: 520, y: 520, rotation: 45 })))).toBeLessThan(0)
  })

  it('notices a wall corner poking into a unit', () => {
    expect(outsideBy(lShape, footprint(unit({ x: 1000, y: 1000 })))).toBe(0)
    expect(outsideBy(lShape, footprint(unit({ x: 1800, y: 1800, width: 800, depth: 800 })))).toBeGreaterThan(100)
  })
})

describe('checks', () => {
  it('passes both sample designs', () => {
    for (const option of options) expect(messages(room, ...option.placements)).toEqual([])
  })

  it('reports units that overlap, but not ones that touch or are stacked', () => {
    expect(messages(room, unit(), unit({ x: 1600 }))).toEqual([])
    expect(messages(room, unit(), unit({ x: 1500, label: 'Other' }))).toEqual(['Other overlaps Unit.'])
    expect(messages(room, unit(), unit({ kind: 'wall', elevation: 1390, height: 720, depth: 350, y: 175 }))).toEqual([])
  })

  it('reports units in walls or through the ceiling', () => {
    expect(messages(room, unit({ x: 200 }))).toEqual(['Unit goes 100 mm into a wall.'])
    expect(messages(room, unit({ height: 2450 }))[0]).toBe('Unit is 50 mm too tall for the ceiling.')
  })

  it('keeps the door swing and window clear', () => {
    // The sample door is on wall 2, which runs right to left from x = 4200, so it spans x = 862 to 1700.
    expect(messages(room, unit({ x: 1200, y: 2400 }))).toEqual(['Unit is in the way of the door on wall 2.'])
    expect(messages(room, unit({ x: 1200, y: 1800 }))).toEqual([])
    expect(messages(room, unit({ x: 2000, height: 1200 }))).toEqual(['Unit covers part of the window on wall 0.'])
    expect(messages(room, unit({ x: 2000, height: 1200, y: 1500 }))).toEqual([])
  })

  it('lets a sink go into a base unit, but not stand on its own', () => {
    const sink = { ...add('Sink', 480, [unit()]), x: 1000, y: 305 }
    expect(messages(room, unit(), sink)).toEqual([])
    expect(messages(room, sink)).toEqual(["Sink isn't over a base unit or worktop."])
  })

  it('sets every kind of hob into a worktop', () => {
    for (const name of ['Hob', 'Induction hob', 'Two-burner gas hob', 'Wok burner', 'Gas and induction hob']) {
      const item = catalogue.find(i => i.name === name)!
      const hob = { ...add(name, item.widths[0], [unit()]), x: 1000, y: 305 }
      expect(messages(room, unit({ width: 1000 }), hob)).toEqual([])
      expect(messages(room, hob)).toEqual([`${name} isn't over a base unit or worktop.`])
      expect(snap(room, hob, 2000, 400, [])).toMatchObject({ rotation: 0, y: 305 })
    }
  })

  /** The sample room with wall 0 further out, as after a corrected scan. What stands in it stays where it was. */
  const movedOut = (by: number): Room => ({ ...room, corners: room.corners.map(c => (c.y === 0 ? { ...c, y: -by } : c)) })

  it('lists a unit that stands off its wall', () => {
    expect(messages(movedOut(50), unit({ label: 'Base unit' }))).toEqual(['Base unit stands 50 mm off wall 0.'])
    for (const [by, listed] of [[15, false], [16, true], [99, true], [100, false]] as const)
      expect(messages(movedOut(by), unit())).toEqual(listed ? [`Unit stands ${by} mm off wall 0.`] : [])
    for (const over of [
      { kind: 'wall', elevation: 1390, height: 720, depth: 350, y: 175 }, { kind: 'tall', height: 2100 },
      ...(['oven', 'cooker', 'fridgeFreezer', 'dishwasher', 'washer', 'boiler', 'hood'] as const).map(model => ({ kind: 'appliance' as const, model })),
    ] as Partial<Placement>[]) expect(messages(movedOut(50), unit(over))).toEqual(['Unit stands 50 mm off wall 0.'])
    // On every wall, and on one that isn't square.
    expect(messages(room, unit({ x: 3850, y: 1500, rotation: 90 }))).toEqual(['Unit stands 50 mm off wall 1.'])
    expect(messages(room, unit({ x: 3500, y: 2650, rotation: 180 }))).toEqual(['Unit stands 50 mm off wall 2.'])
    expect(messages(room, unit({ x: 350, y: 1500, rotation: 270 }))).toEqual(['Unit stands 50 mm off wall 3.'])
    expect(messages(movedOut(50), unit({ rotation: 359.5 }))).toEqual(['Unit stands 47 mm off wall 0.'])
  })

  it('leaves units that are meant to stand free', () => {
    // A little off is how real units are fitted, and far off is on purpose.
    for (const off of [0, 15, 120, 180]) expect(messages(room, unit({ y: 300 + off }))).toEqual([])
    // An island, and one that has its side or its front to the wall beside it.
    expect(messages(room, unit({ x: 2000, y: 1400 }))).toEqual([])
    for (const rotation of [90, 180, 270]) expect(messages(room, unit({ x: 1000, y: 350, rotation }))).toEqual([])
    expect(messages(room, unit({ y: 353, rotation: 2 }))).toEqual([])
    for (const over of [{ model: 'table' }, { model: 'chair' }, { model: 'duct', elevation: 2200, height: 150 }] as Partial<Placement>[])
      expect(messages(movedOut(50), unit({ kind: 'appliance', ...over }))).toEqual([])
    expect(messages(movedOut(50), unit({ model: 'panel', depth: 18, y: 9 }))).toEqual([])
    const worktop = unit({ kind: 'worktop', model: 'worktop', label: 'Worktop', height: 40, elevation: 870 })
    const hob = unit({ kind: 'appliance', model: 'hob', label: 'Hob', depth: 510, height: 50, elevation: 910 })
    expect(messages(movedOut(50), worktop, hob)).toEqual([])
  })

  it('goes by the wall that is right behind a unit', () => {
    // Pipes are boxed in along half of wall 0, so a unit that reaches past the box can't go further back.
    const boxed: Room = { ...room, openings: [], services: [], corners: [{ x: 0, y: 0 }, { x: 2000, y: 0 }, { x: 2000, y: 80 }, { x: 4200, y: 80 }, { x: 4200, y: 3000 }, { x: 0, y: 3000 }] }
    expect(messages(boxed, unit({ x: 2000, y: 380 }))).toEqual([])
    expect(messages(boxed, unit({ x: 1700, y: 380 }))).toEqual(['Unit stands 80 mm off wall 0.'])
    expect(messages(boxed, unit({ x: 2300, y: 430 }))).toEqual(['Unit stands 50 mm off wall 2.'])
    // In an L, the wall round the corner faces the same way, and isn't behind it.
    expect(messages(lShape, unit({ x: 3000, y: 1650, rotation: 180 }))).toEqual(['Unit stands 50 mm off wall 2.'])
    expect(messages(lShape, unit({ x: 1000, y: 1650, rotation: 180 }))).toEqual([])
  })

  it('leaves a unit that is set forward under a worktop that goes back to the wall', () => {
    const run = [unit({ x: 700, y: 350 }), unit({ x: 1300, y: 350, kind: 'appliance', model: 'dishwasher' })]
    const worktop = (over: Partial<Placement> = {}) =>
      unit({ kind: 'worktop', model: 'worktop', label: 'Worktop', width: 1200, depth: 650, height: 40, elevation: 870, x: 1000, y: 325, ...over })
    const off = ['Unit stands 50 mm off wall 0.', 'Unit stands 50 mm off wall 0.']
    expect(messages(room, ...run, worktop())).toEqual([])
    expect(messages(room, ...run, worktop({ width: 600, x: 700 }), worktop({ width: 600, x: 1300 }))).toEqual([])
    // The unit's feet may be a little lower.
    expect(messages(room, ...run, worktop({ elevation: 890 }))).toEqual([])
    // Not if it stands off the wall too, covers only one of them and the other is apart, or is under a cabinet on the wall.
    expect(messages(room, ...run, worktop({ depth: 600, y: 350 }))).toEqual(off)
    expect(messages(room, run[0], { ...run[1], x: 1400 }, worktop({ width: 600, x: 700 }))).toEqual(off.slice(1))
    expect(messages(movedOut(20), ...run, worktop())).toEqual(off.map(m => m.replace('50', '70')))
    expect(messages(room, unit({ kind: 'wall', elevation: 1390, height: 720, depth: 350, y: 225 }), worktop())).toEqual(off.slice(1))
  })

  it('leaves a unit in line with a neighbour that is set forward under a worktop', () => {
    const base = unit({ x: 1000, y: 350 })
    const worktop = unit({ kind: 'worktop', model: 'worktop', label: 'Worktop', depth: 650, height: 40, elevation: 870, x: 1000, y: 325 })
    const beside = (over: Partial<Placement> = {}) => unit({ kind: 'tall', label: 'Larder', height: 2100, x: 1600, y: 350, ...over })
    const r = { ...room, openings: [] }
    expect(messages(r, base, worktop, beside())).toEqual([])
    expect(messages(r, base, worktop, beside({ kind: 'appliance', model: 'cooker', x: 400, height: 910 }))).toEqual([])
    expect(messages(r, base, worktop, beside({ x: 1612, y: 345 }))).toEqual([])
    // Not one that is further off or nearer, stands apart, is over it, or is next to one that isn't excused.
    expect(messages(r, base, worktop, beside({ y: 370 }))).toEqual(['Larder stands 70 mm off wall 0.'])
    expect(messages(r, base, worktop, beside({ y: 320 }))).toEqual(['Larder stands 20 mm off wall 0.'])
    expect(messages(r, base, worktop, beside({ x: 1650 }))).toEqual(['Larder stands 50 mm off wall 0.'])
    expect(messages(r, base, worktop, beside({ kind: 'wall', elevation: 1390, height: 720 }))).toEqual(['Larder stands 50 mm off wall 0.'])
    // Round the corner is another run.
    const corner = [{ ...base, x: 3850 }, { ...worktop, x: 3850 }]
    expect(messages(r, ...corner, beside({ x: 3850, y: 950, rotation: 90 }))).toEqual(['Larder stands 50 mm off wall 1.'])
    expect(messages(r, base, beside())).toEqual(['Unit stands 50 mm off wall 0.', 'Larder stands 50 mm off wall 0.'])
    expect(messages(r, base, worktop, beside(), beside({ label: 'Next', x: 2200 }))).toEqual(['Next stands 50 mm off wall 0.'])
  })

  it('tells services of one kind outside the room apart', () => {
    const at = (...points: [string, number, number][]) =>
      findProblems({ ...room, services: points.map(([kind, x, y]) => ({ kind, x, y, height: 300 })) }, [])
    expect(at(['electric', 2000, -50], ['water', 2000, -50], ['electric', 4250, 1500]).map(p => p.message)).toEqual([
      'The electric point by wall 0 is outside the room.', 'The water point is outside the room.', 'The electric point by wall 1 is outside the room.',
    ])
    expect(at(['electric', 1000, -50], ['electric', 2000, -60], ['electric', 4250, 1500], ['electric', 3000, 1000])).toEqual([
      { message: '2 electric points by wall 0 are outside the room.', placements: [] },
      { message: 'The electric point by wall 1 is outside the room.', placements: [] },
    ])
    expect(at(['gas', 1000, -50], ['gas', 2000, -60]).map(p => p.message)).toEqual(['2 gas points by wall 0 are outside the room.'])
  })

  it('lists a service outside the room', () => {
    const at = (kind: string, x: number, y: number): Room => ({ ...room, services: [{ kind, x, y, height: 300 }] })
    expect(findProblems(at('water', 2100, -16), [])).toEqual([{ message: 'The water point is outside the room.', placements: [] }])
    expect(messages(at('gas', 4250, 3050))).toEqual(['The gas point is outside the room.'])
    for (const [x, y] of [[2100, -15], [2100, 0], [4215, 1500], [2100, 1500], [0, 0]]) expect(messages(at('water', x, y))).toEqual([])
    expect(figuresFor(at('water', 2100, -50), options[0].placements).problems).toBe(1)
    // It is every design's, and no unit's.
    expect(findProblems(at('water', 2100, -50), options[0].placements).flatMap(p => p.placements)).toEqual([])
  })

  it('works out comparison figures', () => {
    const figures = figuresFor(room, options[0].placements)
    expect(figures.baseStorage).toBe(2000)
    expect(figures.worktop).toBeCloseTo(2.6 * 0.6 - 0.78 * 0.5)
  })
})

describe('a door that says which side it is hinged', () => {
  // Wall 2 runs right to left along the top of the page, so its far end is on the left as you face it.
  const door = { kind: 'door' as const, wall: 2, offset: 2500, width: 838, height: 1981, sill: 0 }
  const wall = wallsOf(room)[2], x = (along: number) => wall.start.x - along, y = wall.start.y
  const has = (hinge: 'left' | 'right' | undefined, px: number, py: number) =>
    clearZone(wall, { ...door, hinge }).some(p => Math.hypot(p.x - px, p.y - py) < 1)

  it('swings into the room from that side', () => {
    expect(has('left', x(3338), y - 838)).toBe(true)
    expect(has('left', x(2500), y - 838)).toBe(false)
    expect(has('right', x(2500), y - 838)).toBe(true)
    expect(has('right', x(3338), y - 838)).toBe(false)
  })

  it('keeps the whole square clear if nobody has said', () => {
    expect(clearZone(wall, door)).toHaveLength(4)
  })

  it('leaves room for a unit where it does not swing', () => {
    const r = { ...room, openings: [{ ...door, hinge: 'left' as const }] }
    const box = unit({ width: 200, depth: 200, x: x(2610), y: y - 730 })
    expect(messages(r, box)).toEqual([])
    expect(messages({ ...room, openings: [door] }, box)).toEqual(['Unit is in the way of the door on wall 2.'])
    expect(messages(r, { ...box, x: x(3200) })).toEqual(['Unit is in the way of the door on wall 2.'])
  })
})

describe('snap', () => {
  it('puts a unit square to the nearest wall, on every wall', () => {
    expect(snap(room, unit(), 2000, 400, [])).toMatchObject({ x: 2000, y: 300, rotation: 0 })
    expect(snap(room, unit(), 3800, 1500, [])).toMatchObject({ x: 3900, y: 1500, rotation: 90 })
    expect(snap(room, unit(), 2500, 2600, [])).toMatchObject({ x: 2500, y: 2700, rotation: 180 })
    expect(snap(room, unit(), 350, 1500, [])).toMatchObject({ x: 300, y: 1500, rotation: 270 })
  })

  it('closes small gaps to corners and neighbours', () => {
    expect(snap(room, unit(), 350, 330, [])).toMatchObject({ x: 300, y: 300 })
    expect(snap(room, unit(), 1640, 330, [unit()])).toMatchObject({ x: 1600, y: 300 })
    // Against a unit on the next wall, it stops at that unit's front.
    expect(snap(room, unit(), 3350, 330, [unit({ x: 3900, y: 300, rotation: 90 })])).toMatchObject({ x: 3300, y: 300 })
  })

  it('ignores neighbours at a different height', () => {
    const wallUnit = unit({ kind: 'wall', elevation: 1390, height: 720, depth: 350 })
    expect(snap(room, wallUnit, 1640, 200, [unit()])).toMatchObject({ x: 1640, y: 175 })
  })

  it('follows a wall that is not square and leaves no overlap with it', () => {
    const skewed: Room = { ...lShape, corners: [{ x: 0, y: 0 }, { x: 4000, y: 0 }, { x: 4000, y: 3000 }, { x: 0, y: 2800 }] }
    const placed = snap(skewed, unit(), 2000, 2600, [])
    expect(placed.rotation).toBeCloseTo(182.86)
    expect(outsideBy(skewed, footprint(placed))).toBeLessThan(2)
  })

  it('leaves a unit in the middle of the room where it was dropped', () => {
    expect(snap(room, unit({ rotation: 30 }), 2003, 1498, [])).toMatchObject({ x: 2000, y: 1500, rotation: 30 })
  })
})

describe('catalogue', () => {
  it('matches new units to the worktop height already in use', () => {
    const existing = [unit({ height: 877 })]
    expect(add('Dishwasher', 600, existing).height).toBe(877)
    expect(add('Hob', 590, existing).elevation).toBe(917)
    const sink = add('Sink', 780, existing)
    expect(sink.elevation + sink.height).toBe(922)
    const hood = add('Hood', 600, existing)
    expect([hood.elevation, hood.elevation + hood.height]).toEqual([1667, 2400])
  })
})

describe('selecting', () => {
  it('lists what is under a point from the top down', () => {
    const oven = add('Oven', 600), stack = [oven, add('Hood', 600, [oven]), add('Hob', 590, [oven]), unit({ x: 9000 })]
    expect(unitsAt(stack, { x: 2000, y: 1500 })).toEqual([1, 2, 0])
  })

  it('allows for turned units', () => {
    const turned = [unit({ x: 0, y: 0, width: 1000, depth: 200, rotation: 90 })]
    expect(unitsAt(turned, { x: 0, y: 450 })).toEqual([0])
    expect(unitsAt(turned, { x: 450, y: 0 })).toEqual([])
  })
})

describe('worktops', () => {
  const worktop = unit({ kind: 'worktop', model: 'worktop', width: 2000, x: 1000, depth: 610, y: 305, elevation: 870, height: 40 })

  it('draws one on a unit unless a worktop of its own already covers it', () => {
    expect(needsWorktop(unit(), [unit({ x: 1600 })])).toBe(true)
    expect(needsWorktop(unit(), [worktop])).toBe(false)
    expect(needsWorktop(unit({ kind: 'appliance', model: 'washer', height: 848 }), [worktop])).toBe(false)
  })

  it('still draws one beside a worktop, or under a shelf', () => {
    expect(needsWorktop(unit({ x: 2400 }), [worktop])).toBe(true)
    expect(needsWorktop(unit(), [{ ...worktop, elevation: 1400 }])).toBe(true)
    expect(needsWorktop(unit({ model: 'oven', kind: 'appliance' }), [])).toBe(true)
    expect(needsWorktop(unit({ kind: 'wall' }), [])).toBe(false)
  })
})

describe('blanking panels', () => {
  const panel = (over: Partial<Placement> = {}) => unit({ model: 'panel', label: 'Panel', width: 18, height: 870, ...over })

  it('are as high as the units beside them', () => {
    expect(add('Blanking panel', 300, [unit({ height: 900 })])).toMatchObject({ kind: 'base', model: 'panel', width: 300, depth: 18, height: 900, elevation: 0 })
  })

  it('have no worktop, storage or doors of their own', () => {
    expect(needsWorktop(panel(), [])).toBe(false)
    expect(hingeOf(panel())).toBeNull()
    expect(figuresFor(room, [panel()])).toMatchObject({ baseStorage: 0, worktop: 0 })
    expect(splashbackPanels(room, [panel()])).toEqual([])
  })

  it("don't set the worktop height for new units", () => {
    expect(add('Base unit', 600, [panel({ height: 2000 }), unit({ height: 900 })]).height).toBe(900)
  })

  it('can touch units but not overlap them', () => {
    expect(messages(room, unit(), panel({ x: 1309 }))).toEqual([])
    expect(messages(room, unit(), panel({ x: 1290 }))).toEqual(['Panel overlaps Unit.'])
  })
})

describe('hoods and ducts', () => {
  it('makes a box hood reach the ceiling, lined up over a hob', () => {
    const hob = { ...add('Hob', 590, [unit()]), x: 1000, y: 305 }, hood = add('Box hood', 900, [unit()])
    expect(hood.elevation).toBe(910 + 750)
    expect(hood.elevation + hood.height).toBe(2400)
    expect(snap(room, hood, 1030, 300, [hob])).toMatchObject({ x: 1000, rotation: 0 })
  })

  it('lets a duct run into a hood, but not through a wall unit', () => {
    const hood = { ...add('Box hood', 900, [unit()]), x: 1000, y: 250 }, duct = { ...add('Duct', 1500, [unit()]), x: 1900, y: 130, elevation: 2170 }
    expect(messages(room, unit(), hood, duct)).toEqual([])
    const tall = unit({ kind: 'wall', elevation: 1390, height: 900, depth: 350, x: 1900, y: 175 })
    expect(messages({ ...room, openings: [] }, tall, duct)).toEqual(['Duct overlaps Unit.'])
  })

  it('fits a duct between the wall units and the ceiling', () => {
    const wallUnit = unit({ kind: 'wall', elevation: 1390, height: 720, depth: 350, y: 175 })
    const duct = { ...add('Duct', 1500, [unit()]), x: 1000, y: 130, elevation: 2170 }
    expect(duct).toMatchObject({ depth: 150, height: 150 })
    expect(messages(room, unit(), wallUnit, duct)).toEqual([])
    expect(messages(room, { ...duct, elevation: 2300 })).toEqual(['Duct is 50 mm too tall for the ceiling.'])
  })
})

describe('what is beneath a unit', () => {
  const boiler = unit({ kind: 'appliance', model: 'boilerOnView', width: 440, depth: 338, height: 720, x: 1000, y: 169, elevation: 1180 })

  it('measures down to the worktop under it, or to the floor', () => {
    expect(dropBelow(boiler, [boiler, unit({ height: 877 })])).toBe(1180 - 917)
    expect(dropBelow(boiler, [unit({ kind: 'worktop', model: 'worktop', elevation: 877, height: 40 })])).toBe(1180 - 917)
    expect(dropBelow(boiler, [unit({ x: 3000 })])).toBe(1180)
  })

  it('ignores what is higher up, and what it only touches', () => {
    expect(dropBelow(boiler, [unit({ kind: 'wall', elevation: 1390, height: 720 }), unit({ x: 1520 })])).toBe(1180)
  })
})

describe('sinks', () => {
  const undermounted = (width: number) => unit({ kind: 'appliance', model: 'sinkUndermount', width, depth: 505, height: 220 })

  it('carves a drainer beside an undermounted bowl, from front to back of it', () => {
    expect(bowlOf(undermounted(900))).toEqual({ s: [0, 450], d: [105, 505] })
    expect(drainerOf(undermounted(900))).toEqual({ s: [450, 900], d: [105, 505] })
  })

  it('leaves the drainer out when there is only room for the bowl', () => {
    expect(bowlOf(undermounted(450)).s).toEqual([0, 450])
    expect(drainerOf(undermounted(500))).toBeNull()
    expect(drainerOf(unit({ kind: 'appliance', model: 'sink', width: 900 }))).toBeNull()
  })

  it('puts an undermounted sink level with the top of the worktop', () => {
    const sink = add('Undermounted sink', 900, [unit({ height: 877 })])
    expect(sink.elevation + sink.height).toBe(917)
    expect(messages(room, unit({ width: 1200 }), { ...sink, x: 1000, y: 308 })).toEqual([])
  })
})

describe('doors', () => {
  it('hinges on the left up to 650 wide, and in pairs above that, unless told otherwise', () => {
    expect(hingeOf(unit({ width: 650 }))).toBe('left')
    expect(hingeOf(unit({ width: 800 }))).toBe('both')
    expect(hingeOf(unit({ width: 494, hinge: 'both' }))).toBe('both')
    expect(hingeOf(unit({ width: 800, hinge: 'right' }))).toBe('right')
  })

  it('gives a fridge freezer one door, and things without doors none', () => {
    expect(hingeOf(unit({ kind: 'appliance', model: 'fridgeFreezer', width: 700 }))).toBe('left')
    expect(hingeOf(unit({ model: 'drawers' }))).toBeNull()
    expect(hingeOf(unit({ kind: 'appliance', model: 'oven' }))).toBeNull()
  })
})

describe('products', () => {
  const oven: Product = { name: 'Made-up oven', kind: 'appliance', model: 'oven', width: 594, depth: 548, height: 595, price: 349.99, url: 'https://shop.example/oven' }
  const cabinet: Product = { name: 'Made-up base unit', kind: 'base', model: 'doors', width: 600, depth: 616, height: 880, price: 82 }

  it.each([
    ['METRO 60cm sink base unit', 'Base unit'],
    ['White 3 drawer base unit, 600mm', 'Drawers'],
    ['Built-in electric single oven', 'Oven'],
    ['Oven housing tall unit', 'Tall larder'],
    ['Wall cabinet with 2 doors', 'Wall unit'],
    ['Range cooker with gas hob', 'Cooker'],
    ['Dual fuel range cooker', 'Cooker'],
    ['60cm gas hob with wok burner', 'Hob'],
    ['30cm domino flex induction hob', 'Induction hob'],
    ['30cm domino gas hob', 'Two-burner gas hob'],
    ['30cm domino gas wok hob', 'Wok burner'],
    ['90cm mixed fuel hob', 'Gas and induction hob'],
    ['Gas & induction hob, 90cm', 'Gas and induction hob'],
    ['Integrated 50/50 fridge freezer', 'Fridge freezer'],
    ['50/50 fridge freezer, stainless steel', 'Steel fridge freezer'],
    ['Silver freestanding fridge freezer', 'Steel fridge freezer'],
    ['1.5 bowl stainless steel sink', 'Sink'],
    ['Single bowl undermount sink', 'Undermounted sink'],
    ['Under-mounted kitchen sink 450mm', 'Undermounted sink'],
    ['Chimney cooker hood', 'Hood'],
    ['90cm box chimney hood', 'Box hood'],
    ['Combi boiler 28kW', 'Boiler'],
    ['Boiler housing wall unit', 'Boiler cupboard'],
    ['Free-standing washer dryer', 'Washing machine'],
  ])('works out what %s is', (name, type) => expect(guessItem(name)?.name).toBe(type))

  it('does not guess when the name says nothing', () => expect(guessItem('HBX-500 black')).toBeNull())

  it('leaves a built-in oven the whole of its gap, so the worktop stays level', () => {
    const before = add('Oven', 600)
    const after = replaceWith(oven, before, [], 2400)
    expect(after).toMatchObject({ width: 600, depth: 600, height: 870, x: before.x, y: before.y, product: { price: 349.99 } })
    expect(placeProduct(oven, { x: 0, y: 0 }, [], 2400)).toMatchObject({ width: 600, height: 870, elevation: 0 })
  })

  it('keeps the back of a replaced unit against its wall', () => {
    for (const [rotation, x, y] of [[0, 1000, 300], [90, 3700, 1000], [180, 1000, 2700], [270, 300, 1000]]) {
      const after = replaceWith(cabinet, unit({ x, y, rotation }), [], 2400)
      expect(after).toMatchObject({ width: 600, depth: 616, height: 870, elevation: 0, rotation })
      const reach = { 0: after.y - 308, 90: after.x + 308, 180: after.y + 308, 270: after.x - 308 }[rotation]
      expect(reach).toBe({ 0: 0, 90: 4000, 180: 3000, 270: 0 }[rotation])
    }
  })

  it('keeps the hinge side when one thing with doors replaces another', () => {
    const fridge: Product = { name: 'Made-up fridge freezer', kind: 'appliance', model: 'fridgeFreezerSteel', width: 597, depth: 675, height: 2015 }
    const before = unit({ kind: 'appliance', model: 'fridgeFreezer', hinge: 'right' })
    expect(replaceWith(fridge, before, [], 2400).hinge).toBe('right')
    expect(replaceWith(oven, before, [], 2400).hinge).toBeUndefined()
  })

  it('adds up prices, and counts what has none', () => {
    const ps = [unit({ product: { name: 'A', price: 0.1 } }), unit({ product: { name: 'B', price: 0.2 } }), unit({ product: { name: 'C' } }), unit(), add('Chair', 450)]
    expect(priceOf(ps)).toEqual({ price: 0.3, unpriced: 2 })
    expect(money(1234.5)).toBe('£1,234.50')
    expect(money(82)).toBe('£82')
  })
})

describe('round cut-outs', () => {
  const slab = { s: [0, 1000] as [number, number], d: [0, 600] as [number, number] }
  const left = (...circles: Circle[]) => areaOf(aroundCircles(slab, circles))
  const disc = Math.PI * 150 ** 2

  it('leave the worktop whole when they miss it', () => {
    expect(aroundCircles(slab, [{ s: 2000, d: 300, r: 150 }])).toEqual({ rects: [slab], shapes: [] })
  })

  it('take a whole circle out of the middle', () => {
    expect(600_000 - left({ s: 500, d: 300, r: 150 })).toBeCloseTo(disc, -3)
  })

  it('take only the part that is on the worktop, at an edge or a corner', () => {
    expect(600_000 - left({ s: 500, d: 600, r: 150 })).toBeCloseTo(disc / 2, -3)
    expect(600_000 - left({ s: 1000, d: 600, r: 150 })).toBeCloseTo(disc / 4, -3)
    // A slice under a chord 100 from the centre stays.
    const slice = 150 ** 2 * Math.acos(100 / 150) - 100 * Math.sqrt(150 ** 2 - 100 ** 2)
    expect(600_000 - left({ s: 500, d: 500, r: 150 })).toBeCloseTo(disc - slice, -3)
  })

  it('keep every edge of the cut on the circle or the worktop', () => {
    const { shapes } = aroundCircles(slab, [{ s: 500, d: 500, r: 150 }])
    expect(shapes.length).toBeGreaterThan(0)
    for (const [s, d] of shapes.flat()) {
      const out = Math.hypot(s - 500, d - 500)
      expect(out).toBeGreaterThan(149.9)
      expect(s >= 350 && s <= 650 && d >= 350 && d <= 600).toBe(true)
    }
  })

  const top = unit({ kind: 'worktop', model: 'worktop', width: 2000, x: 2000, elevation: 870, height: 40 })
  const hole = add('Round cut-out', 300, [unit()])

  // Two worktops that meet in an L, with their inside corner at (2000, 600).
  const along = { ...top, x: 1000 }, across = { ...top, width: 1400, depth: 600, x: 2300, y: 700, rotation: 90 }
  const bite = { ...hole, x: 2000, y: 500, rounding: 50 }

  it('round off where the circle meets an outside edge, but not where two worktops join', () => {
    const corners = roundedCorners(bite, [along, across, bite])
    expect(corners).toHaveLength(2)
    const nearest = (x: number, y: number) => Math.min(...corners.flat().map(c => Math.hypot(c.x - x, c.y - y)))
    const reach = Math.sqrt(200 ** 2 - 50 ** 2)
    // The rounding starts on each straight edge, and meets the circle a quarter of the way back.
    expect(nearest(2000 - reach, 600)).toBeLessThan(0.01)
    expect(nearest(2000, 500 + reach)).toBeLessThan(0.01)
    expect(nearest(2000 - reach * 0.75, 500 + 50 * 0.75)).toBeLessThan(0.01)
  })

  it('take the rounded corners out of the worktop too', () => {
    const removed = (rounding?: number) => {
      const q = { ...hole, x: 2000, y: 600, rounding }
      return 1_200_000 - areaOf(aroundCircles({ s: [0, 2000], d: [0, 600] }, circlesIn(top, [top, q])))
    }
    // Between the edge, the circle and the 50 radius, when the centre is on the edge.
    const turn = Math.asin(50 / 200), sliver = (Math.sqrt(200 ** 2 - 50 ** 2) * 50 - 150 ** 2 * turn - 50 ** 2 * (Math.PI / 2 - turn)) / 2
    expect(removed(50) - removed()).toBeCloseTo(2 * sliver, -1)
  })

  it('go through the worktop and stay where they are put', () => {
    expect([hole.width, hole.depth, hole.elevation, hole.elevation + hole.height]).toEqual([300, 300, 870, 910])
    expect(snap(room, hole, 1204, 333, [top])).toEqual({ ...hole, x: 1200, y: 330 })
  })

  it('belong in a worktop, and clash with a sink', () => {
    expect(messages(room, top, { ...hole, x: 2000, y: 500 })).toEqual([])
    expect(messages(room, top, { ...hole, x: 2000, y: 2000 })).toEqual(["Round cut-out isn't over a base unit or worktop."])
    const sink = { ...add('Undermounted sink', 900, [unit()]), x: 2000, y: 300 }
    expect(messages(room, top, sink, { ...hole, x: 2000, y: 500 })).toEqual(['Round cut-out overlaps Undermounted sink.'])
  })

  it('come off the clear worktop, and need no price', () => {
    const whole = figuresFor(room, [top]), cut = figuresFor(room, [top, { ...hole, x: 2000, y: 600 }])
    expect(whole.worktop - cut.worktop).toBeCloseTo(disc / 2 / 1e6, 3)
    expect(cut.unpriced).toBe(whole.unpriced)
  })
})

describe('rounded worktop corners', () => {
  const top = unit({ kind: 'worktop', model: 'worktop', width: 2000, x: 2000, elevation: 870, height: 40 })

  it('are square unless a worktop says otherwise', () => {
    expect(roundedFront(top)).toEqual([])
    expect(roundedFront({ ...unit(), frontCorners: { left: 100 } })).toEqual([])
  })

  it('go on the side you see them on as you face the worktop', () => {
    // A unit is measured from its right end as you face it, and out from its back.
    const [left] = roundedFront({ ...top, frontCorners: { left: 100 } })
    expect(left.square).toEqual({ s: [1900, 2000], d: [500, 600] })
    expect(roundedFront({ ...top, frontCorners: { right: 80 } })[0].square).toEqual({ s: [0, 80], d: [520, 600] })
    for (const [s, d] of left.shape.slice(1)) expect(Math.hypot(s - 1900, d - 500)).toBeCloseTo(100, 6)
    expect(areaOf({ rects: [], shapes: [left.shape] })).toBeCloseTo((Math.PI / 4) * 100 ** 2, -2)
  })

  it('are never bigger than the worktop has room for', () => {
    const [left, right] = roundedFront({ ...top, width: 300, frontCorners: { left: 900, right: 900 } })
    expect([left.square.s, right.square.s]).toEqual([[150, 300], [0, 150]])
  })

  it('come off the clear worktop', () => {
    const lost = figuresFor(room, [top]).worktop - figuresFor(room, [{ ...top, frontCorners: { left: 100 } }]).worktop
    expect(lost).toBeCloseTo((1 - Math.PI / 4) * 0.01, 4)
  })
})

describe('cabinet fronts', () => {
  const blue = { ...defaultFinishes, doors: '#b4c2cc' }

  it('are one colour, satin and with bar handles unless an option says otherwise', () => {
    for (const p of [unit(), unit({ kind: 'wall', elevation: 1300 })])
      expect(frontsOf(p, blue)).toEqual({ colour: '#b4c2cc', gloss: false, handles: true })
  })

  it('can be another colour on the wall, including the cupboard round a boiler', () => {
    const two = { ...blue, wallDoors: '#ffffff' }
    expect(frontsOf(unit({ kind: 'wall', elevation: 1300 }), two).colour).toBe('#ffffff')
    expect(frontsOf(unit({ kind: 'appliance', model: 'boiler', elevation: 1300 }), two).colour).toBe('#ffffff')
    for (const p of [unit(), unit({ kind: 'tall', height: 2100 }), unit({ kind: 'appliance', model: 'dishwasher' })])
      expect(frontsOf(p, two).colour).toBe('#b4c2cc')
  })

  it('can be high gloss with no handles', () => {
    expect(frontsOf(unit(), { ...blue, sheen: 'gloss', handles: 'none' })).toEqual({ colour: '#b4c2cc', gloss: true, handles: false })
  })
})

describe('splashback', () => {
  const plain = { ...room, openings: [] }
  const panels = (r: Room, ...ps: Placement[]) => splashbackPanels(r, ps).map(p => [p.wall, p.from, p.to, p.bottom, p.top])

  it('covers the wall behind a run of units once', () => {
    expect(panels(plain, unit(), unit({ x: 1600 }))).toEqual([[0, 700, 1900, 910, 1310]])
  })

  it('reaches into a corner where the unit faces the other way', () => {
    const corner = unit({ x: 3900, y: 300, rotation: 90 })
    expect(panels(plain, unit({ x: 3300 }), corner)).toEqual([[0, 3000, 4200, 910, 1310], [1, 0, 600, 910, 1310]])
  })

  it('follows a worktop past the units under it', () => {
    const worktop = unit({ kind: 'worktop', model: 'worktop', width: 2000, x: 1000, elevation: 870, height: 40 })
    expect(panels(plain, unit(), worktop)).toEqual([[0, 0, 2000, 910, 1310]])
  })

  it('leaves the wall behind a worktop with no units bare', () => {
    expect(panels(plain, unit({ kind: 'worktop', model: 'worktop', elevation: 870, height: 40 }))).toEqual([])
  })

  const shelf = unit({ kind: 'worktop', model: 'worktop', width: 2000, x: 1000, elevation: 870, height: 40 })
  const above = unit({ kind: 'wall', width: 800, depth: 350, height: 900, x: 400, y: 175, elevation: 1295 })

  it('goes from a worktop with no units up to the cabinets over it, all the way along', () => {
    expect(panels(plain, shelf, above)).toEqual([[0, 0, 2000, 910, 1295]])
  })

  it('goes on from there into a corner where the worktop turns', () => {
    const turned = unit({ kind: 'worktop', model: 'worktop', width: 2000, x: 3900, y: 1000, rotation: 90, elevation: 870, height: 40 })
    expect(panels(plain, { ...shelf, x: 2600 }, turned, { ...above, x: 2200 })).toEqual([[0, 1600, 4200, 910, 1295]])
  })

  it('ignores cabinets that are not over the worktop, and a boiler that is', () => {
    expect(panels(plain, shelf, { ...above, x: 3000 })).toEqual([])
    expect(panels(plain, shelf, { ...above, kind: 'appliance', model: 'boilerOnView' })).toEqual([])
  })

  it('stops at the sill under a window, and carries on beside it', () => {
    const window = { kind: 'window' as const, wall: 0, offset: 1000, width: 500, height: 1000, sill: 1000 }
    expect(panels({ ...room, openings: [window] }, unit({ width: 1000 }))).toEqual([[0, 500, 1000, 910, 1310], [0, 1000, 1500, 910, 975]])
  })

  const hood = unit({ kind: 'appliance', model: 'hood', depth: 480, height: 700, y: 240, elevation: 1660 })

  it('goes up to a hood', () => {
    expect(panels(plain, unit({ width: 1000 }), hood)).toEqual([[0, 500, 700, 910, 1310], [0, 700, 1300, 910, 1660], [0, 1300, 1500, 910, 1310]])
  })

  it('goes up to a box hood too', () => {
    expect(panels(plain, unit({ width: 1000 }), { ...hood, model: 'hoodBox' })[1]).toEqual([0, 700, 1300, 910, 1660])
  })

  it('fills the small gaps between a hood and the units beside it', () => {
    const beside = unit({ kind: 'wall', width: 300, depth: 350, height: 900, x: 1470, y: 175, elevation: 1300 })
    expect(panels(plain, unit({ width: 1000 }), hood, beside)).toEqual([[0, 500, 700, 910, 1310], [0, 700, 1320, 910, 1660], [0, 1320, 1500, 910, 1310]])
  })

  it('ignores a hood that is not over the worktop or not on the wall', () => {
    expect(panels(plain, unit(), { ...hood, x: 2500 }, { ...hood, y: 1500 })).toEqual([[0, 700, 1300, 910, 1310]])
  })
})

describe('notes', () => {
  const note = (name: string, section: Note['section'], title = name): Note =>
    ({ name, section, title, outOfDate: false, size: 1, updatedAt: '2027-01-01T00:00:00Z' })

  it('are listed by section, leaving out empty ones', () => {
    const found = bySection([note('b.jpg', 'photos', 'Sink'), note('a.md', 'notes'), note('c.jpg', 'photos', 'Hood')])
    expect(found.map(s => [s.title, s.notes.map(n => n.title)])).toEqual([['Notes', ['a.md']], ['Photos', ['Hood', 'Sink']]])
  })

  it('put the newest baseline first, counting 10 as more than 9', () => {
    const found = bySection(['Version 9', 'Version 10', 'Version 1'].map(t => note(`${t}.json`, 'baselines', t)))
    expect(found[0].notes.map(n => n.title)).toEqual(['Version 10', 'Version 9', 'Version 1'])
  })

  it('link to each other by name, and open other sites in a new tab', () => {
    const all = [note('corner-e.png', 'drawings')]
    expect(linkTo('corner-e.png', all)).toEqual({ href: '#notes/corner-e.png' })
    expect(linkTo('https://example.com/a.png', all)).toEqual({ href: 'https://example.com/a.png', target: '_blank', rel: 'noreferrer' })
    expect(linkTo('missing.png', all)).toEqual({})
  })
})

describe('mist in a resin floor', () => {
  const steps = Array.from({ length: 64 }, (_, i) => i / 64)
  const all = steps.flatMap(x => steps.map(y => mistAt(x, y)))

  it('is mostly dark, with some pale cloud', () => {
    expect(Math.min(...all)).toBeGreaterThanOrEqual(0)
    expect(Math.max(...all)).toBeLessThanOrEqual(1)
    expect(all.filter(v => v < 0.4).length / all.length).toBeGreaterThan(0.5)
    expect(all.filter(v => v > 0.7).length / all.length).toBeGreaterThan(0.03)
  })

  it('meets itself at every edge, so a big floor has no seams', () => {
    for (const t of steps) {
      expect(mistAt(1, t)).toBeCloseTo(mistAt(0, t), 6)
      expect(mistAt(t, 1)).toBeCloseTo(mistAt(t, 0), 6)
    }
  })

  it('drifts rather than jumps', () => {
    for (const t of steps) expect(Math.abs(mistAt(t, 0.3) - mistAt(t + 0.001, 0.3))).toBeLessThan(0.08)
  })
})
