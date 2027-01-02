import { useRef, type KeyboardEvent, type PointerEvent } from 'react'
import { roundedCorners, roundedFront } from './cutout'
import { clearZone, fromWall, unitsAt, wallsOf, type Point } from './geometry'
import { isInset, modelOf, type Placement, type Room } from './model'
import { snap } from './snap'

type Props = {
  room: Room
  placements: Placement[]
  selected: number | null
  problems: Set<number>
  hideWallUnits: boolean
  /** Units can be selected but not moved. */
  locked: boolean
  onSelect: (i: number | null) => void
  /** `merge` is true for every step of a drag after the first. */
  onMove: (i: number, to: Placement, merge: boolean) => void
}

const path = (points: Point[]) => points.map(p => `${p.x},${-p.y}`).join(' ')

/** A worktop with rounded front corners. Its front is at the top, and its left end as you face it is on the right. */
function outline(p: Placement) {
  const [w, d] = [p.width / 2, p.depth / 2]
  const corner = (at: number) => roundedFront(p).find(c => c.square.s.includes(at))?.square
  const size = (at: number) => { const c = corner(at); return c ? c.s[1] - c.s[0] : 0 }
  const [left, right] = [size(p.width), size(0)]
  return `M${-w} ${d}V${-d + right}A${right} ${right} 0 0 1 ${-w + right} ${-d}H${w - left}A${left} ${left} 0 0 1 ${w} ${-d + left}V${d}Z`
}

/** The room from above, in millimetres with Y up the page. Drag units to move them. */
export function PlanView({ room, placements, selected, problems, hideWallUnits, locked, onSelect, onMove }: Props) {
  const svg = useRef<SVGSVGElement>(null)
  const drag = useRef<{ i: number; dx: number; dy: number; started: boolean; beneath: number | null } | null>(null)
  const xs = room.corners.map(c => c.x), ys = room.corners.map(c => c.y)
  const [x0, x1, y0, y1] = [Math.min(...xs), Math.max(...xs), Math.min(...ys), Math.max(...ys)]
  const margin = 350
  const walls = wallsOf(room)

  const shown = (i: number) => !hideWallUnits || placements[i].elevation < 1000

  const toRoom = (e: PointerEvent): Point => {
    const p = new DOMPoint(e.clientX, e.clientY).matrixTransform(svg.current!.getScreenCTM()!.inverse())
    return { x: p.x, y: -p.y }
  }

  const start = (e: PointerEvent, top: number) => {
    e.stopPropagation()
    const at = toRoom(e)
    // Clicking the selected unit again selects the one beneath it, such as an oven under a hob.
    const here = unitsAt(placements, at).filter(shown), chosen = here.indexOf(selected ?? -1)
    const i = chosen < 0 ? top : here[chosen]
    const beneath = chosen < 0 ? null : here[(chosen + 1) % here.length]
    onSelect(i)
    drag.current = { i, dx: placements[i].x - at.x, dy: placements[i].y - at.y, started: false, beneath }
    svg.current!.setPointerCapture(e.pointerId)
    svg.current!.focus()
  }

  const move = (e: PointerEvent) => {
    const d = drag.current
    if (!d) return
    const at = toRoom(e), p = placements[d.i]
    const x = at.x + d.dx, y = at.y + d.dy
    if (!d.started && Math.hypot(x - p.x, y - p.y) < 15) return
    const others = placements.filter((_, j) => j !== d.i)
    // Hold Alt to place something exactly, without snapping.
    const to = e.altKey ? { ...p, x: Math.round(x), y: Math.round(y) } : snap(room, p, x, y, others)
    if (!locked) onMove(d.i, to, d.started)
    d.started = true
  }

  const end = () => {
    const d = drag.current
    drag.current = null
    if (d && !d.started && d.beneath !== null) onSelect(d.beneath)
  }

  const nudge = (e: KeyboardEvent) => {
    const step = ({ ArrowLeft: [-1, 0], ArrowRight: [1, 0], ArrowUp: [0, 1], ArrowDown: [0, -1] } as Record<string, number[]>)[e.key]
    if (!step || selected === null || locked) return
    e.preventDefault()
    const by = e.shiftKey ? 100 : 10, p = placements[selected]
    onMove(selected, { ...p, x: p.x + step[0] * by, y: p.y + step[1] * by }, e.repeat)
  }

  // Draw from the floor up, so that wall units sit on top of base units.
  const order = placements.map((_, i) => i).sort((a, b) => placements[a].elevation - placements[b].elevation
    || Number(isInset(placements[a])) - Number(isInset(placements[b])))

  return (
    <svg
      ref={svg} className={locked ? 'plan locked' : 'plan'} tabIndex={0} role="application"
      aria-label={locked ? 'Plan of the room.' : 'Plan of the room. Use arrow keys to move the selected unit.'}
      viewBox={`${x0 - margin} ${-y1 - margin} ${x1 - x0 + 2 * margin} ${y1 - y0 + 2 * margin}`}
      onPointerDown={() => onSelect(null)} onPointerMove={move} onPointerUp={end}
      onPointerCancel={() => { drag.current = null }} onKeyDown={nudge}
    >
      <polygon className="room" points={path(room.corners)} />
      {walls.map(w => {
        const label = fromWall(w, w.length / 2, -180)
        return (
          <text key={w.index} className="dimension" x={label.x} y={-label.y}>{Math.round(w.length)}</text>
        )
      })}
      {room.openings.map((o, i) => {
        const w = walls[o.wall]
        const a = fromWall(w, o.offset, 0), b = fromWall(w, o.offset + o.width, 0)
        return (
          <g key={i} className={`opening ${o.kind}`}>
            {o.kind !== 'window' && <polygon className="clear" points={path(clearZone(w, o))} />}
            <line x1={a.x} y1={-a.y} x2={b.x} y2={-b.y} />
          </g>
        )
      })}
      {room.services.map((s, i) => (
        <g key={i} className="service" transform={`translate(${s.x} ${-s.y})`}>
          <title>{`${s.kind}, ${s.height} mm up`}</title>
          <circle r={45} />
          <text y={22}>{s.kind[0].toUpperCase()}</text>
        </g>
      ))}
      {order.filter(shown).map(i => {
        const p = placements[i]
        const classes = ['unit', p.elevation >= 1000 ? 'high' : '', modelOf(p), i === selected ? 'selected' : '', problems.has(i) ? 'problem' : '']
        return (
          <g key={i} className={classes.join(' ')} transform={`translate(${p.x} ${-p.y}) rotate(${-p.rotation})`} onPointerDown={e => start(e, i)}>
            <title>{p.label}</title>
            {modelOf(p) === 'cutOut' ? <circle r={Math.min(p.width, p.depth) / 2} /> : <>
            {roundedFront(p).length ? <path d={outline(p)} /> : <rect x={-p.width / 2} y={-p.depth / 2} width={p.width} height={p.depth} />}
            {modelOf(p) !== 'panel' && <><line className="front" x1={-p.width / 2 + Math.max(20, p.frontCorners?.right ?? 0)} x2={p.width / 2 - Math.max(20, p.frontCorners?.left ?? 0)} y1={-p.depth / 2 + 25} y2={-p.depth / 2 + 25} />
            <text transform={`rotate(${p.rotation > 90 && p.rotation <= 270 ? 180 : 0})`} y={p.elevation >= 1000 ? 95 : 25}>
              {p.label.length * 48 > p.width ? p.label.slice(0, Math.max(3, Math.floor(p.width / 52))) + '…' : p.label}
            </text></>}
            </>}
          </g>
        )
      })}
      {placements.filter(p => p.rounding).flatMap(p => roundedCorners(p, placements)).map((corner, i) => <polygon key={i} className="gone" points={path(corner)} />)}
    </svg>
  )
}
