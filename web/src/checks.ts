import { clearZone, footprint, outsideBy, overlapDepth, shadow, wallsOf } from './geometry'
import { areaOf, aroundCircles, circlesIn, roundedFront } from './cutout'
import { hasWorktop, isHood, isInset, modelOf, type Placement, type Room } from './model'

export type Problem = { message: string; placements: number[] }

/** Scans and tapes are only so good, and real units are scribed to fit, so ignore anything smaller. */
const TOLERANCE = 15

/** Everything in an option that wouldn't work in the room, in plain English. */
export function findProblems(room: Room, placements: Placement[]): Problem[] {
  const problems: Problem[] = []
  const walls = wallsOf(room)
  const shapes = placements.map(footprint)
  const top = (p: Placement) => p.elevation + p.height

  placements.forEach((p, i) => {
    const out = outsideBy(room, shapes[i])
    if (out > TOLERANCE) problems.push({ message: `${p.label} goes ${Math.round(out)} mm into a wall.`, placements: [i] })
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
  return problems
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
