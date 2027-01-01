import { modelOf, type Placement } from './model'

/** A rectangle on a unit: along it from its left end as seen from above with its back at the bottom, and out from its back. */
export type Hole = { s: [number, number]; d: [number, number] }

const BOWL = 450
/** Behind an undermounted bowl: the tap, and the stone that has to be left around its hole. */
const BEHIND = 105
const LEAST_DRAINER = 200

/** The bowl of a sink, in the sink's own measurements. The drainer is on the left as you face it. */
export function bowlOf(p: Placement): Hole {
  if (modelOf(p) === 'sinkUndermount') return { s: [0, drainerOf(p) ? BOWL : p.width], d: [BEHIND, p.depth] }
  const width = Math.min(p.width - 60, 400)
  return { s: [45, 45 + width], d: [75, p.depth - 45] }
}

/** The part of the worktop carved into a drainer beside an undermounted bowl, if there is room for one. */
export function drainerOf(p: Placement): Hole | null {
  if (modelOf(p) !== 'sinkUndermount' || p.width < BOWL + LEAST_DRAINER) return null
  return { s: [BOWL, p.width], d: [BEHIND, p.depth] }
}
