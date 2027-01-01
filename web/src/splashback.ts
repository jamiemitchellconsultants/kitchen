import { footprint, shadow, wallsOf } from './geometry'
import { hasWorktop, isHood, modelOf, WORKTOP_THICKNESS, type Placement, type Room } from './model'

const HEIGHT = 400
/** How far a unit can be from a wall, or a worktop from its neighbour's height, and still belong with it. */
const GAP = 40
/** Room for the window board. */
const UNDER_SILL = 25
/** The widest gap beside a hood that is tiled along with it. */
const BESIDE_HOOD = 100

/** A stretch of splashback, as distances along its wall and heights above the floor. */
export type Panel = { wall: number; from: number; to: number; bottom: number; top: number }

const surfaceOf = (p: Placement) => p.elevation + p.height + (hasWorktop(p) ? WORKTOP_THICKNESS : 0)

/**
 * Splashbacks go along every wall that units back onto, for as far as the worktop runs. That includes the corners,
 * where the unit faces the other way. They go up to a hood and stop at window sills. A worktop with no units against
 * its wall gets none, unless there are cabinets over it to tile up to.
 */
export function splashbackPanels(room: Room, placements: Placement[]): Panel[] {
  return wallsOf(room).flatMap(wall => {
    const against = placements
      .map(p => {
        const turned = (wall.angle - p.rotation + 720) % 360
        const s = shadow(wall, footprint(p))
        return {
          from: Math.max(0, s.from), to: Math.min(wall.length, s.to), near: s.near, model: modelOf(p), kind: p.kind,
          surface: surfaceOf(p), underside: p.elevation, hasSurface: hasWorktop(p) || ['worktop', 'cooker'].includes(modelOf(p)),
          square: Math.min(turned % 90, 90 - (turned % 90)) < 5,
          backs: modelOf(p) !== 'worktop' && Math.min(turned, 360 - turned) < 5,
        }
      })
      .filter(s => s.square && Math.abs(s.near) < GAP && s.to > s.from)
      .sort((a, b) => a.from - b.from)

    const runs: (typeof against)[] = []
    for (const s of against.filter(s => s.hasSurface)) {
      const run = runs.find(r => r.some(o => s.from <= o.to + GAP && Math.abs(o.surface - s.surface) <= GAP))
      if (run) run.push(s)
      else runs.push([s])
    }

    return runs.flatMap(run => {
      const from = Math.min(...run.map(s => s.from)), to = Math.max(...run.map(s => s.to))
      const bottom = Math.max(...run.map(s => s.surface))
      const over = against.filter(s => s.kind === 'wall' && s.backs && s.underside > bottom && s.from < to && s.to > from)
      const level = run.some(s => s.backs) ? bottom + HEIGHT : Math.min(...over.map(s => s.underside))
      if (level === Infinity) return []
      const openings = room.openings.filter(o => o.wall === wall.index)
      const hoods = against.filter(h => isHood(h.model) && h.backs && h.underside > bottom).map(h => {
        const beside = against.filter(s => s !== h && s.surface > bottom + HEIGHT && s.underside < h.underside)
        const left = Math.max(...beside.map(s => s.to).filter(at => at <= h.from)), right = Math.min(...beside.map(s => s.from).filter(at => at >= h.to))
        return {
          from: h.from - left < BESIDE_HOOD ? left : h.from, to: right - h.to < BESIDE_HOOD ? right : h.to, underside: h.underside,
        }
      })
      const ends = [from, to, ...hoods.flatMap(h => [h.from, h.to]), ...openings.flatMap(o => [o.offset, o.offset + o.width])]
        .filter(at => at >= from && at <= to).sort((a, b) => a - b)
      return ends.slice(1).map((end, i) => {
        const start = ends[i], middle = (start + end) / 2
        const sills = openings.filter(o => o.offset < middle && middle < o.offset + o.width).map(o => o.sill - UNDER_SILL)
        const undersides = hoods.filter(h => h.from < middle && middle < h.to).map(h => h.underside)
        const top = Math.min(Math.max(level, ...undersides), room.ceilingHeight, ...sills)
        return { wall: wall.index, from: start, to: end, bottom, top }
      }).filter(p => p.to - p.from > 1 && p.top - p.bottom > 10)
    })
  })
}
