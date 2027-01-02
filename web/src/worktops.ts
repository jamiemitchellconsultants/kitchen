import { footprint, overlapDepth } from './geometry'
import { hasWorktop, modelOf, WORKTOP_THICKNESS, type Placement } from './model'

/** How far apart two worktops can be in height and still be the same one. */
export const LEVEL = 60

/** Whether to draw a worktop on a unit. A worktop placed over the unit takes its place. */
export function needsWorktop(p: Placement, others: Placement[]): boolean {
  if (!hasWorktop(p)) return false
  const top = p.elevation + p.height + WORKTOP_THICKNESS, half = Math.min(p.width, p.depth) / 2
  return !others.some(q => modelOf(q) === 'worktop' && Math.abs(q.elevation + q.height - top) <= LEVEL
    && overlapDepth(footprint(p), footprint(q)) > half)
}

/** How far it is from a unit's underside down to whatever is beneath it, or to the floor. */
export function dropBelow(p: Placement, others: Placement[]): number {
  const tops = others
    .filter(q => q !== p && overlapDepth(footprint(p), footprint(q)) > 20)
    .map(q => q.elevation + q.height + (hasWorktop(q) ? WORKTOP_THICKNESS : 0))
  return p.elevation - Math.max(0, ...tops.filter(top => top <= p.elevation))
}
