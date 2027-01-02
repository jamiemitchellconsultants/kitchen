import { clearZone, footprint, nearestWall, outsideBy, overlapDepth, shadow, wallsOf, type Point, type Wall } from './geometry'
import { areaOf, aroundCircles, circlesIn, roundedFront } from './cutout'
import { hasWorktop, isHood, isInset, modelOf, type Placement, type Room } from './model'
import { LEVEL } from './worktops'

export type Problem = { message: string; placements: number[] }

/** Scans and tapes are only so good, and real units are scribed to fit, so ignore anything smaller. */
const TOLERANCE = 15

/** Further off than this, a unit is meant to stand free of the wall. */
const FREE = 100

/** Everything in an option that wouldn't work in the room, in plain English. What is only about the room has no placements. */
export function findProblems(room: Room, placements: Placement[]): Problem[] {
  const problems: Problem[] = []
  const walls = wallsOf(room)
  const shapes = placements.map(footprint)
  const standing = placements.map((p, i) => {
    const off = backsOnto(p) ? gapBehind(walls, p, shapes[i]) : null
    if (!off || off.gap <= TOLERANCE || off.gap >= FREE) return null
    return { ...off, isMeant: worktopReaches(off.wall, p, shapes[i], placements) }
  })

  placements.forEach((p, i) => {
    const out = outsideBy(room, shapes[i])
    if (out > TOLERANCE) problems.push({ message: `${p.label} goes ${Math.round(out)} mm into a wall.`, placements: [i] })
    const off = standing[i]
    const isInLine = (q: Placement, j: number) => standing[j]?.isMeant && standing[j].wall === off?.wall
      && Math.abs(standing[j].gap - off.gap) <= TOLERANCE && areBeside(off.wall, p, q)
    if (off && !off.isMeant && !placements.some(isInLine))
      problems.push({ message: `${p.label} stands ${off.gap} mm off wall ${off.wall.index}.`, placements: [i] })
    if (top(p) > room.ceilingHeight)
      problems.push({ message: `${p.label} is ${top(p) - room.ceilingHeight} mm too tall for the ceiling.`, placements: [i] })
    if (isInset(p) && !placements.some((q, j) => (hasWorktop(q) || q.kind === 'worktop') && overlapDepth(shapes[i], shapes[j]) > TOLERANCE))
      problems.push({ message: `${p.label} isn't over a base unit or worktop.`, placements: [i] })

    for (let j = 0; j < i; j++) {
      const q = placements[j]
      if (fitsInside(p, q) || fitsInside(q, p)) continue
      const height = Math.min(top(p), top(q)) - Math.max(p.elevation, q.elevation)
      if (height > TOLERANCE && overlapDepth(shapes[i], shapes[j]) > TOLERANCE)
        problems.push({ message: `${p.label} overlaps ${q.label}.`, placements: [j, i] })
    }

    for (const o of room.openings) {
      const wall = walls[o.wall]
      if (o.kind === 'window') {
        const s = shadow(wall, shapes[i])
        const across = Math.min(s.to, o.offset + o.width) - Math.max(s.from, o.offset)
        const up = Math.min(top(p), o.sill + o.height) - Math.max(p.elevation, o.sill)
        if (s.near < 150 && s.far > 0 && across > TOLERANCE && up > TOLERANCE)
          problems.push({ message: `${p.label} covers part of the window on wall ${o.wall}.`, placements: [i] })
      } else if (p.elevation < o.height && overlapDepth(shapes[i], clearZone(wall, o)) > TOLERANCE) {
        const what = o.kind === 'door' ? 'is in the way of the door' : 'blocks the opening'
        problems.push({ message: `${p.label} ${what} on wall ${o.wall}.`, placements: [i] })
      }
    }
  })
  return [...problems, ...servicesOutside(room, walls)]
}

const top = (p: Placement) => p.elevation + p.height

/** One line for each, and by which wall if there are several of a kind. */
function servicesOutside(room: Room, walls: Wall[]): Problem[] {
  const outside = room.services.filter(s => outsideBy(room, [s]) > TOLERANCE)
  const lines = outside.map(({ kind, ...at }) => {
    if (outside.filter(s => s.kind === kind).length === 1) return `The ${kind} point is outside the room.`
    const wall = nearestWall(walls, at)
    const here = outside.filter(s => s.kind === kind && nearestWall(walls, s) === wall).length
    return here === 1 ? `The ${kind} point by wall ${wall.index} is outside the room.` : `${here} ${kind} points by wall ${wall.index} are outside the room.`
  })
  return [...new Set(lines)].map(message => ({ message, placements: [] }))
}

/** Whether its place is against a wall, rather than in a worktop or wherever there is room. */
const backsOnto = (p: Placement) =>
  p.kind !== 'worktop' && !isInset(p) && !['panel', 'table', 'chair', 'duct'].includes(modelOf(p))

/** The wall right behind a unit that is turned to it, and how far off it is. Any other wall there is further back. */
function gapBehind(walls: Wall[], p: Placement, shape: Point[]): { wall: Wall; gap: number } | null {
  return walls.flatMap(wall => {
    const turn = Math.abs(((wall.angle - p.rotation + 540) % 360) - 180)
    const { from, to, near } = shadow(wall, shape)
    const beside = Math.min(to, wall.length) - Math.max(from, 0)
    // A wall in front of the unit, as round the corner of an L, isn't behind it.
    return turn <= 1 && beside > TOLERANCE && near > -p.depth ? [{ wall, gap: Math.round(near) }] : []
  }).sort((a, b) => a.gap - b.gap)[0] ?? null
}

/** Whether two units stand side by side along a wall, with nothing between them. */
function areBeside(wall: Wall, p: Placement, q: Placement): boolean {
  const a = shadow(wall, footprint(p)), b = shadow(wall, footprint(q))
  const height = Math.min(top(p), top(q)) - Math.max(p.elevation, q.elevation)
  return height > TOLERANCE && Math.abs(Math.max(a.from, b.from) - Math.min(a.to, b.to)) <= TOLERANCE
}

/** Whether a worktop on the unit goes back to the wall. Then the unit is set forward under it on purpose. */
function worktopReaches(wall: Wall, p: Placement, shape: Point[], placements: Placement[]): boolean {
  const unit = shadow(wall, shape)
  const covered = placements.filter(q => q.kind === 'worktop' && Math.abs(q.elevation - top(p)) <= LEVEL)
    .map(q => shadow(wall, footprint(q))).filter(s => s.near <= TOLERANCE && s.far > unit.near)
    .reduce((sum, s) => sum + Math.max(0, Math.min(s.to, unit.to) - Math.max(s.from, unit.from)), 0)
  return covered > p.width / 2
}

function fitsInside(a: Placement, b: Placement): boolean {
  if (isInset(a)) return !isInset(b) && (hasWorktop(b) || b.kind === 'worktop')
  // Only a hood's chimney is as tall as the hood, so a duct can reach it over the canopy.
  if (modelOf(a) === 'duct') return isHood(modelOf(b))
  return modelOf(a) === 'chair' && modelOf(b) === 'table'
}

export type Figures = {
  baseStorage: number; wallStorage: number; tallStorage: number; worktop: number; problems: number
  /** The total price of the real products, and how many units don't have a price yet. */
  price: number; unpriced: number
}

export function priceOf(placements: Placement[]) {
  const prices = placements.map(p => p.product?.price)
  return {
    price: prices.reduce<number>((sum, p) => sum + Math.round((p ?? 0) * 100), 0) / 100,
    unpriced: placements.filter((p, i) => prices[i] === undefined && !['table', 'chair', 'cutOut'].includes(modelOf(p))).length,
  }
}

/** Figures for comparing options. Storage is the total width of cupboards and drawers; worktop is clear area in m². */
export function figuresFor(room: Room, placements: Placement[]): Figures {
  const storage = (kind: Placement['kind']) =>
    placements.filter(p => p.kind === kind && ['doors', 'drawers'].includes(modelOf(p))).reduce((sum, p) => sum + p.width, 0)
  const area = (ps: Placement[]) => ps.reduce((sum, p) => sum + (p.width * p.depth) / 1e6, 0)
  const tops = placements.filter(p => hasWorktop(p) || p.kind === 'worktop')
  const left = tops.reduce((sum, p) => sum + areaOf(aroundCircles({ s: [0, p.width], d: [0, p.depth] }, circlesIn(p, placements)))
    - roundedFront(p).reduce((lost, { square, shape }) => lost + areaOf({ rects: [square], shapes: [] }) - areaOf({ rects: [], shapes: [shape] }), 0), 0) / 1e6
  const surface = left - area(placements.filter(p => isInset(p) && modelOf(p) !== 'cutOut'))
  return {
    baseStorage: storage('base'), wallStorage: storage('wall'), tallStorage: storage('tall'),
    worktop: Math.max(0, surface), problems: findProblems(room, placements).length,
    ...priceOf(placements),
  }
}
