import { footprint, overlapDepth } from './geometry'
import { hasWorktop, modelOf, WORKTOP_THICKNESS, type Placement } from './model'

/** How far apart two worktops can be in height and still be the same one. */
const LEVEL = 60

/** Whether to draw a worktop on a unit. A worktop placed over the unit takes its place. */
export function needsWorktop(p: Placement, others: Placement[]): boolean {
  if (!hasWorktop(p)) return false
  const top = p.elevation + p.height + WORKTOP_THICKNESS, half = Math.min(p.width, p.depth) / 2
  return !others.some(q => modelOf(q) === 'worktop' && Math.abs(q.elevation + q.height - top) <= LEVEL
    && overlapDepth(footprint(p), footprint(q)) > half)
}
