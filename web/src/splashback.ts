import { footprint, shadow, wallsOf } from './geometry'
import { hasWorktop, modelOf, WORKTOP_THICKNESS, type Placement, type Room } from './model'

const HEIGHT = 400
/** How far a unit can be from a wall, or a worktop from its neighbour's height, and still belong with it. */
const GAP = 40
/** Room for the window board. */
const UNDER_SILL = 25

/** A stretch of splashback, as distances along its wall and heights above the floor. */
export type Panel = { wall: number; from: number; to: number; bottom: number; top: number }

const surfaceOf = (p: Placement) => p.elevation + p.height + (hasWorktop(p) ? WORKTOP_THICKNESS : 0)

/**
 * Splashbacks go along every wall that units back onto, for as far as the worktop runs. That includes the corners,
 * where the unit faces the other way. They stop at window sills, and a worktop with no units against its wall gets none.
 */
export function splashbackPanels(room: Room, placements: Placement[]): Panel[] {
  return wallsOf(room).flatMap(wall => {
    const against = placements
      .filter(p => hasWorktop(p) || ['worktop', 'cooker'].includes(modelOf(p)))
      .map(p => {
        const turned = (wall.angle - p.rotation + 720) % 360
        const s = shadow(wall, footprint(p))
        return {
          from: Math.max(0, s.from), to: Math.min(wall.length, s.to), surface: surfaceOf(p), near: s.near,
          square: Math.min(turned % 90, 90 - (turned % 90)) < 5,
          backs: modelOf(p) !== 'worktop' && Math.min(turned, 360 - turned) < 5,
        }
      })
      .filter(s => s.square && Math.abs(s.near) < GAP && s.to > s.from)
      .sort((a, b) => a.from - b.from)

    const runs: (typeof against)[] = []
    for (const s of against) {
      const run = runs.find(r => r.some(o => s.from <= o.to + GAP && Math.abs(o.surface - s.surface) <= GAP))
      if (run) run.push(s)
      else runs.push([s])
    }

    return runs.filter(run => run.some(s => s.backs)).flatMap(run => {
      const from = Math.min(...run.map(s => s.from)), to = Math.max(...run.map(s => s.to))
      const bottom = Math.max(...run.map(s => s.surface))
      const openings = room.openings.filter(o => o.wall === wall.index)
      const ends = [from, to, ...openings.flatMap(o => [o.offset, o.offset + o.width])]
        .filter(at => at >= from && at <= to).sort((a, b) => a - b)
      return ends.slice(1).map((end, i) => {
        const start = ends[i], middle = (start + end) / 2
        const sills = openings.filter(o => o.offset < middle && middle < o.offset + o.width).map(o => o.sill - UNDER_SILL)
        return { wall: wall.index, from: start, to: end, bottom, top: Math.min(bottom + HEIGHT, room.ceilingHeight, ...sills) }
      }).filter(p => p.to - p.from > 1 && p.top - p.bottom > 10)
    })
  })
}
