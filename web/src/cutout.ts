import type { Point } from './geometry'
import { hasWorktop, modelOf, WORKTOP_THICKNESS, type Placement } from './model'
import type { Hole } from './sink'
import { needsWorktop } from './worktops'

type Range = [number, number]

/** A round hole, in the measurements of the worktop it goes through. */
export type Circle = { s: number; d: number; r: number; corners?: Corner[] }

/** Where a straight edge turns into a round hole: an arc from `start`, on the edge, to `end`, on the hole. */
type Corner = {
  disc: { s: number; d: number; r: number }
  start: [number, number]; end: [number, number]
  /** Where the edge would have met the hole. */
  tip: [number, number]
  /** Whether rounding takes this point away. */
  takes: (s: number, d: number) => boolean
}

/** What is left of a worktop: whole rectangles, and the shapes around each circle as lists of corners. */
export type Left = { rects: Hole[]; shapes: [number, number][][] }

/** Cuts a rectangle out of another, leaving up to four. */
export function cut(rect: Hole, hole: Hole): Hole[] {
  const s: Range = [Math.max(rect.s[0], hole.s[0]), Math.min(rect.s[1], hole.s[1])]
  const d: Range = [Math.max(rect.d[0], hole.d[0]), Math.min(rect.d[1], hole.d[1])]
  if (s[0] >= s[1] || d[0] >= d[1]) return [rect]
  return [
    { s: [rect.s[0], s[0]] as Range, d: rect.d }, { s: [s[1], rect.s[1]] as Range, d: rect.d },
    { s, d: [rect.d[0], d[0]] as Range }, { s, d: [d[1], rect.d[1]] as Range },
  ].filter(r => r.s[1] - r.s[0] > 0.5 && r.d[1] - r.d[0] > 0.5)
}

/** Cuts round holes, and any rounded corners they have, out of a rectangle. The holes must not overlap each other. */
export function aroundCircles(rect: Hole, circles: Circle[]): Left {
  const boxes = circles.map(c => {
    const points = (c.corners ?? []).flatMap(f => [f.start, f.end])
    const range = (axis: 0 | 1, middle: number): Range =>
      [Math.min(middle - c.r, ...points.map(p => p[axis])), Math.max(middle + c.r, ...points.map(p => p[axis]))]
    return { s: range(0, c.s), d: range(1, c.d) }
  })
  return {
    rects: boxes.reduce((left, box) => left.flatMap(r => cut(r, box)), [rect]),
    shapes: circles.flatMap((c, i) => {
      const s: Range = [Math.max(rect.s[0], boxes[i].s[0]), Math.min(rect.s[1], boxes[i].s[1])]
      const d: Range = [Math.max(rect.d[0], boxes[i].d[0]), Math.min(rect.d[1], boxes[i].d[1])]
      return s[0] < s[1] && d[0] < d[1] ? around(c, s, d) : []
    }),
  }
}

/** What is left of a rectangle around one hole, found by going along it in narrow strips that end wherever an edge turns. */
function around(c: Circle, s: Range, d: Range): [number, number][][] {
  const corners = c.corners ?? []
  const discs = [c, ...corners.map(f => f.disc)]
  const gone = (at: number, out: number) => Math.hypot(at - c.s, out - c.d) < c.r || corners.some(f => f.takes(at, out))

  const edges: ((at: number) => number)[] = [() => d[0], () => d[1], ...discs.flatMap(o => [1, -1].map(side =>
    (at: number) => o.d + side * Math.sqrt(Math.max(0, o.r ** 2 - (at - o.s) ** 2))))]
  const reaches = (edge: number, at: number) => edge < 2 || Math.abs(at - discs[(edge - 2) >> 1].s) < discs[(edge - 2) >> 1].r

  const stops = [
    ...s, ...corners.flatMap(f => [f.start[0], f.end[0]]),
    ...discs.flatMap(o => [
      ...Array.from({ length: 97 }, (_, i) => o.s - o.r * Math.cos((Math.PI * i) / 96)),
      ...d.flatMap(out => {
        const half = o.r ** 2 - (out - o.d) ** 2
        return half > 0 ? [o.s - Math.sqrt(half), o.s + Math.sqrt(half)] : []
      }),
    ]),
  ].filter(at => at >= s[0] && at <= s[1]).sort((a, b) => a - b).filter((at, i, all) => i === 0 || at - all[i - 1] > 1e-6)

  // A strip carries on the shape before it if it lies between the same two edges.
  const shapes: [number, number][][] = []
  let open: { low: number; high: number; stops: number[] }[] = []
  const close = (run: (typeof open)[number]) => shapes.push([
    ...run.stops.map((at): [number, number] => [at, edges[run.low](at)]),
    ...[...run.stops].reverse().map((at): [number, number] => [at, edges[run.high](at)]),
  ])
  for (let i = 1; i < stops.length; i++) {
    const [from, to] = [stops[i - 1], stops[i]], middle = (from + to) / 2
    const here = edges.map((edge, n) => ({ n, out: edge(middle) }))
      .filter(e => reaches(e.n, middle) && e.out >= d[0] && e.out <= d[1]).sort((a, b) => a.out - b.out)
    const solid: { low: number; high: number }[] = []
    for (let k = 1; k < here.length; k++) {
      const [low, high] = [here[k - 1], here[k]]
      if (high.out - low.out < 1e-6 || gone(middle, (low.out + high.out) / 2)) continue
      if (k > 1 && solid.at(-1)?.high === low.n) solid.at(-1)!.high = high.n
      else solid.push({ low: low.n, high: high.n })
    }
    const next = solid.map(part => {
      const before = open.find(run => run.low === part.low && run.high === part.high)
      return before ? { ...before, stops: [...before.stops, to] } : { ...part, stops: [from, to] }
    })
    open.filter(run => !next.some(n => n.low === run.low && n.high === run.high)).forEach(close)
    open = next
  }
  open.forEach(close)
  return shapes
}

/** A worktop's rounded front corners: the square each one takes up, and the quarter circle that is left of it. */
export function roundedFront(p: Placement): { square: Hole; shape: [number, number][] }[] {
  if (modelOf(p) !== 'worktop') return []
  const { left, right } = p.frontCorners ?? {}
  const most = Math.min(p.depth, left && right ? p.width / 2 : p.width)
  return [{ radius: left, end: p.width, way: -1 }, { radius: right, end: 0, way: 1 }].flatMap(({ radius, end, way }) => {
    if (!radius) return []
    const r = Math.min(radius, most), middle = [end + way * r, p.depth - r]
    const arc = Array.from({ length: 33 }, (_, i): [number, number] => {
      const a = (Math.PI * i) / 64
      return [middle[0] - way * r * Math.cos(a), middle[1] + r * Math.sin(a)]
    })
    return [{
      square: { s: [Math.min(end, middle[0]), Math.max(end, middle[0])] as Range, d: [p.depth - r, p.depth] as Range },
      shape: [[middle[0], middle[1]] as [number, number], ...arc],
    }]
  })
}

/** The area of what is left, in square millimetres. */
export function areaOf({ rects, shapes }: Left): number {
  const shape = (points: [number, number][]) => Math.abs(points.reduce((sum, [s, d], i) => {
    const [s2, d2] = points[(i + 1) % points.length]
    return sum + s * d2 - s2 * d
  }, 0)) / 2
  return rects.reduce((sum, r) => sum + (r.s[1] - r.s[0]) * (r.d[1] - r.d[0]), 0) + shapes.reduce((sum, p) => sum + shape(p), 0)
}

const turned = (x: number, y: number, degrees: number): Point => {
  const a = (degrees * Math.PI) / 180
  return { x: x * Math.cos(a) - y * Math.sin(a), y: x * Math.sin(a) + y * Math.cos(a) }
}
const hasTop = (p: Placement, all: Placement[]) => modelOf(p) === 'worktop' || needsWorktop(p, all)
const levelOf = (p: Placement) => p.elevation + p.height + (hasWorktop(p) ? WORKTOP_THICKNESS : 0)

/** The round cut-outs in an option, in the measurements of one of its worktops. */
export function circlesIn(p: Placement, all: Placement[]): Circle[] {
  if (!hasWorktop(p) && modelOf(p) !== 'worktop') return []
  return all.filter(q => modelOf(q) === 'cutOut').map(q => {
    const at = turned(q.x - p.x, q.y - p.y, -p.rotation)
    const circle = { s: at.x + p.width / 2, d: at.y + p.depth / 2, r: Math.min(q.width, q.depth) / 2 }
    return q.rounding ? { ...circle, corners: cornersOf(p, circle, q.rounding, all) } : circle
  })
}

/** Rounds off each place where a hole meets an edge of a worktop, apart from where another worktop carries on. */
function cornersOf(p: Placement, c: Circle, radius: number, all: Placement[]): Corner[] {
  const others = all.filter(q => q !== p && hasTop(q, all) && Math.abs(levelOf(q) - levelOf(p)) <= 60)
  const joined = ([s, d]: [number, number]) => {
    const at = turned(s - p.width / 2, d - p.depth / 2, p.rotation)
    return others.some(q => {
      const local = turned(at.x + p.x - q.x, at.y + p.y - q.y, -q.rotation)
      return Math.abs(local.x) <= q.width / 2 + 1 && Math.abs(local.y) <= q.depth / 2 + 1
    })
  }
  const edges = [
    { across: c.s, along: c.d, length: p.depth, point: (a: number, i: number): [number, number] => [i, a] },
    { across: p.width - c.s, along: c.d, length: p.depth, point: (a: number, i: number): [number, number] => [p.width - i, a] },
    { across: c.d, along: c.s, length: p.width, point: (a: number, i: number): [number, number] => [a, i] },
    { across: p.depth - c.d, along: c.s, length: p.width, point: (a: number, i: number): [number, number] => [a, p.depth - i] },
  ]
  // `across` is how far the middle of the hole is in from the edge, and may be outside it.
  return edges.flatMap(({ across, along, length, point }) => {
    const reach = (c.r + radius) ** 2 - (radius - across) ** 2
    if (Math.abs(across) >= c.r || reach <= 0) return []
    return [1, -1].flatMap(way => {
      const tip = along + way * Math.sqrt(c.r ** 2 - across ** 2), start = along + way * Math.sqrt(reach)
      if (Math.min(tip, start) < 0 || Math.max(tip, start) > length || joined(point(tip + way * 3, -5))) return []
      const [s, d] = point(start, radius), back = c.r / (c.r + radius)
      return [{
        disc: { s, d, r: radius }, start: point(start, 0), tip: point(tip, 0),
        end: [c.s + (s - c.s) * back, c.d + (d - c.d) * back] as [number, number],
        takes: (x: number, y: number) => {
          // Only the sliver between the edge, the hole and the line that joins their middles.
          const [ox, oy] = point(along, 0), [ix, iy] = point(along, 1), [ax, ay] = point(along + way, 0)
          const inward = (x - ox) * (ix - ox) + (y - oy) * (iy - oy), t = ((x - ox) * (ax - ox) + (y - oy) * (ay - oy)) / (way * (start - along))
          return t >= 0 && t <= 1 && inward >= 0 && inward <= across + (radius - across) * t && Math.hypot(x - s, y - d) > radius
        },
      }]
    })
  })
}

/** The slivers that rounding takes away beside a cut-out, as outlines in the room. */
export function roundedCorners(q: Placement, all: Placement[]): Point[][] {
  return all.filter(p => hasTop(p, all)).flatMap(p => circlesIn(p, [q, ...all.filter(o => o !== q && modelOf(o) !== 'cutOut')])
    .flatMap(c => (c.corners ?? []).map(({ disc, start, end, tip }) => {
      const arc = (middle: { s: number; d: number }, from: [number, number], to: [number, number]) => {
        const a = Math.atan2(from[1] - middle.d, from[0] - middle.s), r = Math.hypot(from[0] - middle.s, from[1] - middle.d)
        let turn = Math.atan2(to[1] - middle.d, to[0] - middle.s) - a
        if (Math.abs(turn) > Math.PI) turn -= Math.sign(turn) * 2 * Math.PI
        return Array.from({ length: 13 }, (_, i): [number, number] =>
          [middle.s + r * Math.cos(a + (turn * i) / 12), middle.d + r * Math.sin(a + (turn * i) / 12)])
      }
      return [...arc(disc, start, end), ...arc(c, end, tip)].map(([s, d]) => {
        const at = turned(s - p.width / 2, d - p.depth / 2, p.rotation)
        return { x: at.x + p.x, y: at.y + p.y }
      })
    })))
}
