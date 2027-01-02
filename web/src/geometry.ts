import type { Opening, Placement, Room } from './model'

export type Point = { x: number; y: number }

const sub = (a: Point, b: Point): Point => ({ x: a.x - b.x, y: a.y - b.y })
const dot = (a: Point, b: Point) => a.x * b.x + a.y * b.y
const cross = (a: Point, b: Point) => a.x * b.y - a.y * b.x

/** A wall, with unit vectors along it and into the room. Corners are anticlockwise, so the room is on the left. */
export type Wall = { index: number; start: Point; length: number; along: Point; inward: Point; angle: number }

export function wallsOf(room: Room): Wall[] {
  return room.corners.map((start, index) => {
    const v = sub(room.corners[(index + 1) % room.corners.length], start)
    const length = Math.hypot(v.x, v.y)
    const along = { x: v.x / length, y: v.y / length }
    const angle = ((Math.atan2(v.y, v.x) * 180) / Math.PI + 360) % 360
    return { index, start, length, along, inward: { x: -along.y, y: along.x }, angle }
  })
}

/** Where a point is relative to a wall: how far along it, and how far into the room. */
export const toWall = (wall: Wall, p: Point) => {
  const v = sub(p, wall.start)
  return { along: dot(v, wall.along), in: dot(v, wall.inward) }
}

export const fromWall = (wall: Wall, along: number, into: number): Point => ({
  x: wall.start.x + wall.along.x * along + wall.inward.x * into,
  y: wall.start.y + wall.along.y * along + wall.inward.y * into,
})

const radians = (degrees: number) => (degrees * Math.PI) / 180

/** The corners of a placement's footprint: back left, back right, front right, front left, with its back at the bottom. */
export function footprint(p: Placement): Point[] {
  const c = Math.cos(radians(p.rotation)), s = Math.sin(radians(p.rotation))
  return [[-1, -1], [1, -1], [1, 1], [-1, 1]].map(([i, j]) => {
    const u = (i * p.width) / 2, v = (j * p.depth) / 2
    return { x: p.x + u * c - v * s, y: p.y + u * s + v * c }
  })
}

/** The part of a wall that a shape covers, as distances along the wall and into the room. */
export function shadow(wall: Wall, shape: Point[]) {
  const local = shape.map(p => toWall(wall, p))
  return {
    from: Math.min(...local.map(l => l.along)), to: Math.max(...local.map(l => l.along)),
    near: Math.min(...local.map(l => l.in)), far: Math.max(...local.map(l => l.in)),
  }
}

/** How deeply two convex shapes overlap, in millimetres. 0 or less means they don't. */
export function overlapDepth(a: Point[], b: Point[]): number {
  let least = Infinity
  for (const shape of [a, b]) {
    for (let i = 0; i < shape.length; i++) {
      const edge = sub(shape[(i + 1) % shape.length], shape[i])
      const length = Math.hypot(edge.x, edge.y)
      const axis = { x: -edge.y / length, y: edge.x / length }
      const pa = a.map(p => dot(p, axis)), pb = b.map(p => dot(p, axis))
      least = Math.min(least, Math.min(Math.max(...pa), Math.max(...pb)) - Math.max(Math.min(...pa), Math.min(...pb)))
      if (least <= 0) return least
    }
  }
  return least
}

function distanceTo(wall: Wall, p: Point): number {
  const l = toWall(wall, p)
  return Math.hypot(l.along - Math.min(wall.length, Math.max(0, l.along)), l.in)
}

export const nearestWall = (walls: Wall[], p: Point): Wall =>
  walls.reduce((nearest, wall) => (distanceTo(wall, p) < distanceTo(nearest, p) ? wall : nearest))

/** How far a shape sticks out of the room, in millimetres. */
export function outsideBy(room: Room, shape: Point[]): number {
  const walls = wallsOf(room)
  const distance = (p: Point) => Math.min(...walls.map(w => distanceTo(w, p)))
  const stickingOut = shape.filter(p => !inside(room.corners, p)).map(distance)
  // A corner that juts into the room can poke into a unit whose own corners are all inside.
  const pokingIn = room.corners.filter(p => inside(shape, p)).map(p =>
    Math.min(...shape.map((a, i) => {
      const edge = sub(shape[(i + 1) % shape.length], a)
      return Math.abs(cross(edge, sub(p, a))) / Math.hypot(edge.x, edge.y)
    })))
  return Math.max(0, ...stickingOut, ...pokingIn)
}

function inside(polygon: Point[], p: Point): boolean {
  let result = false
  polygon.forEach((a, i) => {
    const b = polygon[(i + 1) % polygon.length]
    if (a.y > p.y !== b.y > p.y && p.x < a.x + ((p.y - a.y) / (b.y - a.y)) * (b.x - a.x)) result = !result
  })
  return result
}

/** The floor that has to stay clear for a door to open into the room or for someone to walk through. */
export function clearZone(wall: Wall, opening: Opening): Point[] {
  const depth = opening.kind === 'door' ? opening.width : 600
  const [a, b] = [opening.offset, opening.offset + opening.width]
  if (opening.kind === 'door' && opening.hinge) {
    // Seen from inside, a wall runs from right to left.
    const [hinge, way] = opening.hinge === 'left' ? [b, -1] : [a, 1]
    const swing = Array.from({ length: 17 }, (_, i) => (i * Math.PI) / 32)
    return [fromWall(wall, hinge, 0), ...swing.map(t => fromWall(wall, hinge + way * depth * Math.cos(t), depth * Math.sin(t)))]
  }
  return [fromWall(wall, a, 0), fromWall(wall, b, 0), fromWall(wall, b, depth), fromWall(wall, a, depth)]
}

/** The units over a point on the plan, highest first. */
export function unitsAt(placements: Placement[], at: Point): number[] {
  return placements.map((p, i) => ({ p, i })).filter(({ p }) => {
    const angle = (p.rotation * Math.PI) / 180, x = at.x - p.x, y = at.y - p.y
    return Math.abs(x * Math.cos(angle) + y * Math.sin(angle)) <= p.width / 2
      && Math.abs(y * Math.cos(angle) - x * Math.sin(angle)) <= p.depth / 2
  }).sort((a, b) => b.p.elevation - a.p.elevation || b.i - a.i).map(({ i }) => i)
}
