import * as THREE from 'three'
import { wallsOf } from '../geometry'
import { defaultFinishes, hasWorktop, modelOf, type DesignOption, type Placement, type Room } from '../model'
import { circlesIn } from '../cutout'
import { bowlOf, drainerOf, type Hole } from '../sink'
import { splashbackPanels } from '../splashback'
import { dropBelow, needsWorktop } from '../worktops'
import { disposeMaterials, makeMaterials } from './materials'
import { buildUnit } from './units'

export type Built = { group: THREE.Group; wallUnits: THREE.Object3D[]; units: THREE.Object3D[]; mirrors: THREE.MeshStandardMaterial[]; dispose: () => void }

/**
 * Builds a room and everything in it, in metres with Y up: room (x, y, height) becomes (x, height, -y).
 *
 * Walls and ceiling are only visible from inside the room, so from outside you can see in past them.
 */
export function buildRoom(room: Room, option: DesignOption): Built {
  const group = new THREE.Group()
  const m = makeMaterials(option.finishes ?? defaultFinishes)
  const H = room.ceilingHeight / 1000

  const outline = new THREE.Shape(room.corners.map(c => new THREE.Vector2(c.x / 1000, c.y / 1000)))
  const floorGeometry = new THREE.ShapeGeometry(outline)
  const uv = floorGeometry.getAttribute('uv')
  for (let i = 0; i < uv.count; i++) uv.setXY(i, (uv.getX(i) * 1000) / m.floorRepeat, (uv.getY(i) * 1000) / m.floorRepeat)
  const floor = new THREE.Mesh(floorGeometry, m.floor)
  floor.rotation.x = -Math.PI / 2
  floor.receiveShadow = true
  group.add(floor)

  const ceilingMaterial = m.ceiling
  ceilingMaterial.side = THREE.BackSide
  const ceiling = new THREE.Mesh(new THREE.ShapeGeometry(outline), ceilingMaterial)
  ceiling.rotation.x = -Math.PI / 2
  ceiling.position.y = H
  group.add(ceiling)

  const panels = m.splashback ? splashbackPanels(room, option.placements) : []
  const sky = new THREE.MeshBasicMaterial({ color: '#dcebf7' })
  for (const wall of wallsOf(room)) {
    // Drawn flat with X along the wall and Y up, then stood up facing into the room.
    const face = new THREE.Group()
    face.position.set(wall.start.x / 1000, 0, -wall.start.y / 1000)
    face.rotation.y = (wall.angle * Math.PI) / 180 + Math.PI
    const L = wall.length / 1000
    const rect = (x0: number, x1: number, y0: number, y1: number) => [
      new THREE.Vector2(-x0, y0), new THREE.Vector2(-x1, y0), new THREE.Vector2(-x1, y1), new THREE.Vector2(-x0, y1)]
    const shape = new THREE.Shape(rect(0, L, 0, H))
    const bar = (x0: number, x1: number, y0: number, y1: number, z0: number, z1: number, material: THREE.Material) => {
      const mesh = new THREE.Mesh(new THREE.BoxGeometry(x1 - x0, y1 - y0, z1 - z0), material)
      mesh.position.set(-(x0 + x1) / 2, (y0 + y1) / 2, (z0 + z1) / 2)
      mesh.castShadow = mesh.receiveShadow = true
      face.add(mesh)
      return mesh
    }
    for (const o of room.openings.filter(o => o.wall === wall.index)) {
      const [a, b] = [o.offset / 1000, (o.offset + o.width) / 1000]
      const [low, high] = [Math.max(o.sill / 1000, 0.001), Math.min((o.sill + o.height) / 1000, H - 0.001)]
      shape.holes.push(new THREE.Path(rect(Math.max(a, 0.001), Math.min(b, L - 0.001), low, high)))
      const t = 0.05
      if (o.kind === 'window') {
        const pane = new THREE.Mesh(new THREE.PlaneGeometry(b - a, high - low), sky)
        pane.position.set(-(a + b) / 2, (low + high) / 2, -0.08)
        face.add(pane)
        bar(a, b, low, low + t, -0.08, -0.03, m.white)
        bar(a, b, high - t, high, -0.08, -0.03, m.white)
        const uprights = o.width > 900 ? [a, (a + b - t) / 2, b - t] : [a, b - t]
        for (const x of uprights) bar(x, x + t, low, high, -0.08, -0.03, m.white)
        bar(a - 0.03, b + 0.03, low - 0.025, low, -0.08, 0.03, m.white)
      } else {
        bar(a - 0.06, a, 0, high + 0.06, -0.02, 0.018, m.white)
        bar(b, b + 0.06, 0, high + 0.06, -0.02, 0.018, m.white)
        bar(a, b, high, high + 0.06, -0.02, 0.018, m.white)
        if (o.kind === 'door') {
          bar(a + 0.003, b - 0.003, 0.006, high - 0.003, -0.045, -0.005, m.white)
          // The handle is on the side away from the hinges, which show because the door opens into the room.
          const [handle, hinge, way] = o.hinge === 'left' ? [a, b, 1] : [b, a, -1]
          const across = (from: number, to: number): [number, number] => [Math.min(from, to), Math.max(from, to)]
          bar(...across(handle + way * 0.05, handle + way * 0.16), 0.995, 1.015, 0.03, 0.045, m.steel)
          bar(...across(handle + way * 0.05, handle + way * 0.07), 0.995, 1.015, -0.005, 0.035, m.steel)
          if (o.hinge) for (const up of [0.2, high / 2, high - 0.2]) bar(hinge - 0.006, hinge + 0.006, up - 0.05, up + 0.05, -0.006, 0.022, m.steel)
        }
      }
    }
    for (const p of panels.filter(p => p.wall === wall.index)) {
      const { geometry, position } = bar(p.from / 1000, p.to / 1000, p.bottom / 1000, p.top / 1000, 0, 0.009, m.splashback!)
      const at = geometry.getAttribute('position'), uv = geometry.getAttribute('uv')
      for (let i = 0; i < at.count; i++)
        uv.setXY(i, (-(at.getX(i) + position.x) * 1000) / m.splashbackRepeat, ((at.getY(i) + position.y) * 1000) / m.splashbackRepeat)
    }
    const mesh = new THREE.Mesh(new THREE.ShapeGeometry(shape), m.walls)
    mesh.receiveShadow = true
    face.add(mesh)
    group.add(face)
  }

  const units = option.placements.map((p, i) => {
    const unit = buildUnit(p, m, holesIn(p, option.placements, bowlOf), circlesIn(p, option.placements), holesIn(p, option.placements, drainerOf), worktopsBeside(p, option.placements), needsWorktop(p, option.placements), dropBelow(p, option.placements))
    unit.userData.placement = i
    group.add(unit)
    return unit
  })

  return {
    group, units, mirrors: m.mirrors,
    wallUnits: units.filter((_, i) => option.placements[i].elevation >= 1000),
    dispose() {
      group.traverse(o => { if (o instanceof THREE.Mesh) o.geometry.dispose() })
      sky.dispose()
      disposeMaterials(m)
    },
  }
}

/** Parts of sinks over a unit's worktop, in the unit's own measurements. Only exact when they are square to each other. */
function holesIn(p: Placement, all: Placement[], part: (sink: Placement) => Hole | null): Hole[] {
  if (!hasWorktop(p) && modelOf(p) !== 'worktop') return []
  return all.filter(q => modelOf(q).startsWith('sink')).flatMap(sink => {
    const hole = part(sink)
    return hole ? [within(p, sink, hole)] : []
  })
}

function worktopsBeside(p: Placement, all: Placement[]): Hole[] {
  if (!hasWorktop(p)) return []
  return all.filter(q => q !== p && (hasWorktop(q) || modelOf(q) === 'worktop'))
    .map(q => within(p, q, { s: [0, q.width], d: [0, q.depth] }))
}

/** A rectangle on one placement, in another's measurements. */
function within(p: Placement, other: Placement, r: Hole): Hole {
  const [a, b] = [[r.s[0], r.d[0]], [r.s[1], r.d[1]]].map(([s, d]) => toLocal(p, toRoom(other, s, d)))
  const range = (x: number, y: number): [number, number] => [Math.min(x, y), Math.max(x, y)]
  return { s: range(a.s, b.s), d: range(a.d, b.d) }
}

const turn = (x: number, y: number, degrees: number) => {
  const a = (degrees * Math.PI) / 180
  return { x: x * Math.cos(a) - y * Math.sin(a), y: x * Math.sin(a) + y * Math.cos(a) }
}
function toRoom(p: Placement, s: number, d: number) {
  const v = turn(s - p.width / 2, d - p.depth / 2, p.rotation)
  return { x: p.x + v.x, y: p.y + v.y }
}
function toLocal(p: Placement, at: { x: number; y: number }) {
  const v = turn(at.x - p.x, at.y - p.y, -p.rotation)
  return { s: v.x + p.width / 2, d: v.y + p.depth / 2 }
}
