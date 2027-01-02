import { hasWorktop, isHood, WORKTOP_THICKNESS, type Placement, type UnitKind, type UnitModel } from './model'

export type Item = {
  name: string
  kind: UnitKind
  model: UnitModel
  widths: number[]
  depth: number
  height: number
  /** Where it goes: on the floor, in the worktop, or at a height above the worktop. */
  place: 'floor' | 'inset' | { above: number }
}

/** Generic units in common UK sizes, to plan with before choosing real products. */
export const catalogue: Item[] = [
  { name: 'Base unit', kind: 'base', model: 'doors', widths: [600, 300, 400, 500, 800, 1000], depth: 600, height: 870, place: 'floor' },
  { name: 'Drawers', kind: 'base', model: 'drawers', widths: [600, 400, 500, 800, 1000], depth: 600, height: 870, place: 'floor' },
  { name: 'Wall unit', kind: 'wall', model: 'doors', widths: [600, 300, 400, 500, 800, 1000], depth: 350, height: 720, place: { above: 480 } },
  { name: 'Tall larder', kind: 'tall', model: 'doors', widths: [600, 300, 400, 500], depth: 600, height: 2100, place: 'floor' },
  { name: 'Blanking panel', kind: 'base', model: 'panel', widths: [600, 300, 100], depth: 18, height: 870, place: 'floor' },
  { name: 'Worktop', kind: 'worktop', model: 'worktop', widths: [1000, 600, 1500, 2000], depth: 600, height: WORKTOP_THICKNESS, place: { above: -WORKTOP_THICKNESS } },
  { name: 'Sink', kind: 'appliance', model: 'sink', widths: [780, 480, 950], depth: 500, height: 190, place: 'inset' },
  { name: 'Undermounted sink', kind: 'appliance', model: 'sinkUndermount', widths: [900, 450, 1000], depth: 505, height: 220, place: 'inset' },
  { name: 'Hob', kind: 'appliance', model: 'hob', widths: [590, 750, 900], depth: 510, height: 50, place: 'inset' },
  { name: 'Induction hob', kind: 'appliance', model: 'hobInduction', widths: [590, 300, 800], depth: 520, height: 50, place: 'inset' },
  { name: 'Two-burner gas hob', kind: 'appliance', model: 'hobTwoBurner', widths: [300], depth: 520, height: 50, place: 'inset' },
  { name: 'Wok burner', kind: 'appliance', model: 'hobWok', widths: [300], depth: 520, height: 50, place: 'inset' },
  { name: 'Gas and induction hob', kind: 'appliance', model: 'hobMixed', widths: [900], depth: 510, height: 50, place: 'inset' },
  { name: 'Round cut-out', kind: 'appliance', model: 'cutOut', widths: [300, 200, 400], depth: 300, height: WORKTOP_THICKNESS, place: 'inset' },
  { name: 'Oven', kind: 'appliance', model: 'oven', widths: [600], depth: 600, height: 870, place: 'floor' },
  { name: 'Hood', kind: 'appliance', model: 'hood', widths: [600, 700, 900], depth: 480, height: 700, place: { above: 750 } },
  { name: 'Box hood', kind: 'appliance', model: 'hoodBox', widths: [600, 900], depth: 500, height: 700, place: { above: 750 } },
  { name: 'Duct', kind: 'appliance', model: 'duct', widths: [1500, 1000, 2000], depth: 150, height: 150, place: { above: 1290 } },
  { name: 'Cooker', kind: 'appliance', model: 'cooker', widths: [600, 900], depth: 600, height: 910, place: 'floor' },
  { name: 'Fridge freezer', kind: 'appliance', model: 'fridgeFreezer', widths: [600, 700, 900], depth: 650, height: 2000, place: 'floor' },
  { name: 'Steel fridge freezer', kind: 'appliance', model: 'fridgeFreezerSteel', widths: [600, 700, 900], depth: 675, height: 2015, place: 'floor' },
  { name: 'Dishwasher', kind: 'appliance', model: 'dishwasher', widths: [600, 450], depth: 600, height: 870, place: 'floor' },
  { name: 'Washing machine', kind: 'appliance', model: 'washer', widths: [600], depth: 600, height: 870, place: 'floor' },
  { name: 'Boiler cupboard', kind: 'appliance', model: 'boiler', widths: [600, 500], depth: 400, height: 900, place: { above: 480 } },
  { name: 'Boiler', kind: 'appliance', model: 'boilerOnView', widths: [440], depth: 338, height: 720, place: { above: 260 } },
  { name: 'Table', kind: 'appliance', model: 'table', widths: [1200, 900, 1600], depth: 750, height: 750, place: 'floor' },
  { name: 'Chair', kind: 'appliance', model: 'chair', widths: [450], depth: 450, height: 900, place: 'floor' },
]

/** The height of the finished worktop already in an option, so that new units match it. */
export function worktopTop(placements: Placement[]): number {
  const unit = placements.find(p => p.kind === 'base' && hasWorktop(p)) ?? placements.find(hasWorktop)
  return unit ? unit.elevation + unit.height + WORKTOP_THICKNESS : 910
}

export function makePlacement(item: Item, width: number, at: { x: number; y: number }, existing: Placement[], ceiling: number): Placement {
  const top = worktopTop(existing)
  const sitsUnder = item.model === 'panel' || hasWorktop({ kind: item.kind, model: item.model } as Placement)
  const height = isHood(item.model) ? Math.max(300, ceiling - top - 750)
    : sitsUnder ? top - WORKTOP_THICKNESS : item.model === 'cooker' ? top : item.height
  const elevation = item.place === 'floor' ? 0
    : item.place === 'inset' ? (item.model === 'sink' ? top + 5 - height : item.model === 'sinkUndermount' || item.model === 'cutOut' ? top - height : top) : top + item.place.above
  return {
    kind: item.kind, model: item.model, label: item.kind === 'appliance' ? item.name : `${item.name} ${width}`,
    width, depth: item.model === 'cutOut' ? width : item.depth, height, x: Math.round(at.x), y: Math.round(at.y), elevation, rotation: 0,
  }
}
