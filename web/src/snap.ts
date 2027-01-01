import { footprint, fromWall, shadow, toWall, wallsOf } from './geometry'
import { isHood, isInset, modelOf, type Placement, type Room } from './model'

const WALL_REACH = 250
const EDGE_REACH = 80
const GRID = 10

/** Where a unit dragged to (x, y) should go: back to a nearby wall, then edge to edge with what's beside it. */
export function snap(room: Room, moving: Placement, x: number, y: number, others: Placement[]): Placement {
  const free = { ...moving, x: Math.round(x / GRID) * GRID, y: Math.round(y / GRID) * GRID }
  const model = modelOf(moving)
  if (model === 'chair' || model === 'cutOut') return free

  const near = wallsOf(room)
    .map(wall => ({ wall, at: toWall(wall, { x, y }) }))
    .filter(({ wall, at }) => wall.length > 200 && at.along > 0 && at.along < wall.length && at.in > -WALL_REACH)
    .map(w => ({ ...w, gap: Math.abs(w.at.in - moving.depth / 2) }))
    .filter(w => w.gap < WALL_REACH)
    .sort((a, b) => a.gap - b.gap)[0]
  if (!near) return free

  const { wall } = near
  // A sink or hob sits centrally in a 600 worktop rather than hard against the wall.
  const setBack = isInset(moving) ? Math.max(0, (610 - moving.depth) / 2) : 0
  const half = moving.width / 2
  const neighbours = others.filter(o => overlapsInHeight(o, moving)).map(o => shadow(wall, footprint(o)))
    .filter(s => s.near < moving.depth && s.far > 0)

  const from = near.at.along - half, to = near.at.along + half
  const moves = [0 - from, wall.length - to, ...neighbours.flatMap(s => [s.to - from, s.from - to])]
  // A hob, hood or sink usually lines up with the middle of the unit below or above it.
  if (isInset(moving) || isHood(model))
    moves.push(...others.map(o => shadow(wall, footprint(o))).filter(s => s.near < moving.depth && s.far > 0)
      .map(s => (s.from + s.to) / 2 - near.at.along))
  const best = moves.sort((a, b) => Math.abs(a) - Math.abs(b))[0]
  const along = Math.abs(best) < EDGE_REACH ? near.at.along + best : Math.round(near.at.along / GRID) * GRID

  const centre = fromWall(wall, along, moving.depth / 2 + setBack)
  return { ...moving, x: Math.round(centre.x), y: Math.round(centre.y), rotation: Math.round(wall.angle * 100) / 100 % 360 }
}

const overlapsInHeight = (a: Placement, b: Placement) =>
  Math.min(a.elevation + a.height, b.elevation + b.height) > Math.max(a.elevation, b.elevation)
