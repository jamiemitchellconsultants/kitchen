import * as THREE from 'three'
import { RoundedBoxGeometry } from 'three/examples/jsm/geometries/RoundedBoxGeometry.js'
import { hingeOf, modelOf, WORKTOP_THICKNESS, type Placement } from '../model'
import { aroundCircles, cut, roundedFront, type Circle } from '../cutout'
import { bowlOf, drainerOf, type Hole } from '../sink'
import { REPEAT, type Materials } from './materials'

/** The height of the rail set in above a door or drawer that has no handle. */
const RAIL = 26

/** Sizes along a unit: from its left end (as seen from above with its back at the bottom), out from its back, and up. */
type Range = [number, number]

/**
 * Builds a unit from boxes measured in millimetres. Its origin is the back left bottom corner of the
 * footprint; the result is in metres, centred on the placement, ready to position in the room.
 */
class Builder {
  readonly group = new THREE.Group()

  constructor(private readonly p: Placement) {}

  private add(geometry: THREE.BufferGeometry, material: THREE.Material, s: number, d: number, h: number) {
    const mesh = new THREE.Mesh(geometry, material)
    mesh.position.set((s - this.p.width / 2) / 1000, h / 1000, -(d - this.p.depth / 2) / 1000)
    mesh.castShadow = mesh.receiveShadow = true
    this.group.add(mesh)
    return mesh
  }

  box(s: Range, d: Range, h: Range, material: THREE.Material, bevel = 0) {
    const size = [s[1] - s[0], h[1] - h[0], d[1] - d[0]].map(v => v / 1000) as [number, number, number]
    if (size.some(v => v <= 0)) return
    const radius = Math.min(bevel / 1000, ...size.map(v => v / 2.01))
    const geometry = bevel ? new RoundedBoxGeometry(...size, 2, radius) : new THREE.BoxGeometry(...size)
    return this.add(geometry, material, (s[0] + s[1]) / 2, (d[0] + d[1]) / 2, (h[0] + h[1]) / 2)
  }

  cylinder(radius: number, length: number, at: [number, number, number], material: THREE.Material, axis: 'up' | 'out' | 'along' = 'up') {
    const mesh = this.add(new THREE.CylinderGeometry(radius / 1000, radius / 1000, length / 1000, 32), material, ...at)
    if (axis === 'out') mesh.rotation.x = Math.PI / 2
    if (axis === 'along') mesh.rotation.z = Math.PI / 2
    return mesh
  }

  ring(radius: number, thickness: number, at: [number, number, number], material: THREE.Material, axis: 'up' | 'out' = 'out') {
    const mesh = this.add(new THREE.TorusGeometry(radius / 1000, thickness / 1000, 12, 48), material, ...at)
    if (axis === 'up') mesh.rotation.x = Math.PI / 2
    return mesh
  }

  /** A flat piece of any shape, given by its corners. */
  slab(points: [number, number][], h: Range, material: THREE.Material) {
    const shape = new THREE.Shape(points.map(([s, d]) => new THREE.Vector2(s / 1000, d / 1000)))
    const geometry = new THREE.ExtrudeGeometry(shape, { depth: (h[1] - h[0]) / 1000, bevelEnabled: false }).rotateX(-Math.PI / 2)
    return this.add(geometry, material, 0, 0, h[0])
  }

  /** The top of a carved drainer: grooves that run along to its left end and get deeper on the way. */
  grooves({ s, d }: Hole, up: number, material: THREE.Material) {
    const pitch = 32, half = 6, deepest = 5, along = s[1] - s[0], out = d[1] - d[0]
    const geometry = new THREE.PlaneGeometry(along / 1000, out / 1000, 24, Math.round(out / 2)).rotateX(-Math.PI / 2)
    const at = geometry.getAttribute('position'), count = Math.floor((out - 30) / pitch), first = (out - (count - 1) * pitch) / 2
    for (let i = 0; i < at.count; i++) {
      const fall = Math.min(1, Math.max(0, 0.96 - (at.getX(i) * 1000 + along / 2) / along))
      const across = out / 2 - at.getZ(i) * 1000, nearest = first + Math.min(count - 1, Math.max(0, Math.round((across - first) / pitch))) * pitch
      const off = Math.abs(across - nearest) / half
      if (off < 1) at.setY(i, (-deepest * fall * Math.sqrt(1 - off * off)) / 1000)
    }
    geometry.computeVertexNormals()
    return this.add(geometry, material, (s[0] + s[1]) / 2, (d[0] + d[1]) / 2, up)
  }

  /** The rail that a front without a handle is opened by. Returns the height left under it. */
  fingerRail(top: number, front: number, m: Materials) {
    this.box([0, this.p.width], [front - 20, front - 17], [top - RAIL, top], m.aluminium)
    return top - RAIL
  }

  /** A level bar between two points, each given as along and out. */
  rail(from: [number, number], to: [number, number], width: number, h: Range, material: THREE.Material) {
    const along = to[0] - from[0], out = to[1] - from[1]
    const size = [Math.hypot(along, out), h[1] - h[0], width].map(v => v / 1000) as [number, number, number]
    const geometry = new RoundedBoxGeometry(...size, 2, Math.min(3, width / 3) / 1000)
    this.add(geometry, material, (from[0] + to[0]) / 2, (from[1] + to[1]) / 2, (h[0] + h[1]) / 2).rotation.y = Math.atan2(out, along)
  }

  tube(points: [number, number, number][], radius: number, material: THREE.Material) {
    const { width, depth } = this.p
    const path = new THREE.CatmullRomCurve3(points.map(([s, d, h]) =>
      new THREE.Vector3((s - width / 2) / 1000, h / 1000, -(d - depth / 2) / 1000)))
    const mesh = new THREE.Mesh(new THREE.TubeGeometry(path, 48, radius / 1000, 12), material)
    mesh.castShadow = true
    this.group.add(mesh)
  }

  pyramid(s: Range, d: Range, h: Range, topScale: number, material: THREE.Material) {
    const geometry = new THREE.CylinderGeometry(topScale * Math.SQRT1_2, Math.SQRT1_2, 1, 4, 1).rotateY(Math.PI / 4)
    geometry.scale((s[1] - s[0]) / 1000, (h[1] - h[0]) / 1000, (d[1] - d[0]) / 1000)
    const flat = geometry.toNonIndexed()
    flat.computeVertexNormals()
    geometry.dispose()
    this.add(flat, material, (s[0] + s[1]) / 2, (d[0] + d[1]) / 2, (h[0] + h[1]) / 2)
  }

  /** An upright bar handle, or a level one if it is wider than it is tall. */
  handle(s: Range, h: Range, front: number, material: THREE.Material) {
    this.box(s, [front + 24, front + 36], h, material, 5)
    const upright = h[1] - h[0] > s[1] - s[0]
    for (const end of [0, 1]) {
      if (upright) this.box(s, [front, front + 26], end ? [h[1] - 40, h[1] - 32] : [h[0] + 32, h[0] + 40], material)
      else this.box(end ? [s[1] - 40, s[1] - 32] : [s[0] + 32, s[0] + 40], [front, front + 26], h, material)
    }
  }

  /** One or two doors across the front, with handles where they meet, or a rail over them if there are none and `rail` is set. */
  doors(h: Range, front: number, handles: Range, rail: boolean, m: Materials) {
    const look = m.unit(this.p), top = look.handles || !rail ? h[1] : this.fingerRail(h[1], front, m)
    const w = this.p.width, hinge = hingeOf(this.p), count = hinge === 'both' ? 2 : 1
    for (let i = 0; i < count; i++) {
      const a = (w / count) * i, b = (w / count) * (i + 1)
      this.box([a + 2, b - 2], [front - 20, front], [h[0] + 2, top - 2], look.front, 2)
      if (!look.handles) continue
      // Seen from the front, the unit's left end is on the right.
      const at = hinge === 'right' || (count === 2 && i === 0) ? b - 45 : a + 45
      this.handle([at - 6, at + 6], handles, front, m.bar)
    }
  }
}

/** Gives a box texture coordinates from its place in the room, so that a pattern runs on across units. */
function worldTexture(mesh: THREE.Mesh, p: Placement, repeat: number) {
  const position = mesh.geometry.getAttribute('position'), normal = mesh.geometry.getAttribute('normal')
  const uv = new Float32Array(position.count * 2)
  const angle = (p.rotation * Math.PI) / 180, c = Math.cos(angle), s = Math.sin(angle)
  for (let i = 0; i < position.count; i++) {
    const lx = (position.getX(i) + mesh.position.x) * 1000, ly = -(position.getZ(i) + mesh.position.z) * 1000
    const up = (position.getY(i) + mesh.position.y) * 1000
    const x = p.x + lx * c - ly * s, y = p.y + lx * s + ly * c
    // Along the unit's own direction, whichever way it faces.
    const along = x * c + y * s, out = -x * s + y * c
    const level = Math.abs(normal.getY(i)) > 0.5
    const [u, v] = level ? [along, out] : Math.abs(normal.getX(i)) > 0.5 ? [out, up] : [along, up]
    uv[i * 2] = u / repeat
    uv[i * 2 + 1] = v / repeat
  }
  mesh.geometry.setAttribute('uv', new THREE.BufferAttribute(uv, 2))
}

/**
 * Draws one placement. `holes` are sink bowls and `circles` round holes to cut through it, `carved` are drainers to
 * leave out of its worktop because the sink draws them, and `neighbours` are units whose
 * own worktops its front edge must not run into, all in its own measurements. `ownTop` adds a worktop to it,
 * and `drop` is how far it is down to what is beneath.
 */
export function buildUnit(p: Placement, m: Materials, holes: Hole[], circles: Circle[], carved: Hole[], neighbours: Hole[], ownTop: boolean, drop: number): THREE.Group {
  const b = new Builder(p)
  const { width: w, depth: d, height: h } = p
  const model = modelOf(p)
  const all: Range = [0, w]
  const look = m.unit(p)
  const top = (from: number, thickness: number, overhang: number) => {
    const without = (piece: Hole, cuts: Hole[]) => cuts.reduce((left, c) => left.flatMap(l => cut(l, c)), [piece])
    const corners = roundedFront(p), up: Range = [from, from + thickness]
    for (const { shape } of corners) worldTexture(b.slab(shape, up, m.worktop), p, REPEAT.wood)
    const edge: Hole[] = overhang ? without({ s: all, d: [d, d + overhang] }, neighbours) : []
    for (const piece of [{ s: all, d: [0, d] as Range }, ...edge].flatMap(piece => without(piece, [...holes, ...carved, ...corners.map(c => c.square)]))) {
      const { rects, shapes } = aroundCircles(piece, circles)
      for (const mesh of [...rects.map(r => b.box(r.s, r.d, up, m.worktop)), ...shapes.map(s => b.slab(s, up, m.worktop))])
        if (mesh) worldTexture(mesh, p, REPEAT.wood)
    }
  }
  const body = (bottom: number) => {
    const pieces = holes.reduce((left, hole) => left.flatMap(l => cut(l, hole)), [{ s: all, d: [0, d - 20] } as Hole])
    for (const piece of pieces) b.box(piece.s, piece.d, [bottom, h], look.carcass)
  }
  const plinth = () => b.box(all, [0, d - 70], [0, 100], look.carcass)
  const knob = (s: number, out: number, up: number, axis: 'up' | 'out') => b.cylinder(19, 26, [s, out, up], m.black, axis)
  const ovenFront = (top: number) => {
    b.box([2, w - 2], [d - 40, d - 4], [top - 115, top - 2], m.steel, 2)
    b.box([2, w - 2], [d - 40, d - 6], [top - 590, top - 120], m.glass, 3)
    b.handle([w * 0.1, w * 0.9], [top - 185, top - 170], d - 6, m.steel)
    for (const s of [0.2, 0.8]) knob(w * s, d + 6, top - 60, 'out')
  }
  const burner = (s: number, out: number, radius: number, up: number) => {
    b.cylinder(radius + 7, 9, [s, out, up + 4.5], m.aluminium)
    b.cylinder(radius, 9, [s, out, up + 13.5], m.burner)
  }
  /** A column of burners, each with its radius, under one cast iron pan support. */
  const gasColumn = (middle: number, half: number, d: Range, up: number, rings: [number, number][]) => {
    const bar: Range = [up + 24, up + 35], between = rings.slice(1).map(([out], i) => (out + rings[i][0]) / 2)
    for (const side of [-half, half]) {
      b.rail([middle + side, d[0]], [middle + side, d[1]], 10, bar, m.castIron)
      for (const out of d) b.cylinder(6, 26, [middle + side, out, up + 13], m.castIron)
    }
    for (const out of [...d, ...between]) b.rail([middle - half, out], [middle + half, out], 10, bar, m.castIron)
    for (const [out, radius] of rings) {
      burner(middle, out, radius, up)
      const gap = radius * 0.75, ends = [...d, ...between].sort((x, y) => x - y)
      for (const side of [-1, 1]) b.rail([middle + side * gap, out], [middle + side * (half + 14), out], 9, [up + 26, up + 38], m.castIron)
      b.rail([middle, out - gap], [middle, ends.filter(e => e < out).at(-1)!], 9, [up + 26, up + 38], m.castIron)
      b.rail([middle, out + gap], [middle, ends.find(e => e > out)!], 9, [up + 26, up + 38], m.castIron)
    }
  }
  const burners = (up: number, d: Range, across: number[]) => {
    const half = Math.min(118, ((across.at(-1)! - across[0]) / (across.length - 1)) / 2 - 8)
    const deep = d[1] - d[0]
    across.forEach((s, i) => gasColumn(s, half, d, up, [[d[0] + deep * 0.26, i % 2 ? 36 : 30], [d[0] + deep * 0.75, i % 2 ? 24 : 46]]))
  }
  const tap = (middle: number, up: number) => {
    b.cylinder(20, 90, [middle, 38, up + 45], m.bar)
    b.tube([[middle, 38, up + 60], [middle, 38, up + 260], [middle, 70, up + 340], [middle, 130, up + 365],
      [middle, 190, up + 330], [middle, 205, up + 220]], 12, m.bar)
    b.box([middle + 15, middle + 70], [32, 44], [up + 60, up + 74], m.bar, 5)
  }
  const hobKnob = (s: number, out: number, up: number, turn = 0) => {
    b.cylinder(25, 2, [s, out, up + 1], m.black)
    b.cylinder(20, 20, [s, out, up + 11], m.aluminium)
    b.rail([s - 18 * Math.sin(turn), out - 18 * Math.cos(turn)], [s + 18 * Math.sin(turn), out + 18 * Math.cos(turn)], 7, [up + 20, up + 25], m.aluminium)
  }
  const hobGlass = (s: Range) => {
    b.box([s[0] + 2.5, s[1] - 2.5], [0, d], [0, 6], m.hobGlass, 1)
    for (const edge of [s[0], s[1] - 2.5]) b.box([edge, edge + 2.5], [0, d], [0, 7], m.aluminium)
  }
  /** The brushed strip along the back of a gas module. */
  const hobBack = (s: Range) => b.box([s[0] + 5, s[1] - 5], [3, 38], [6, 7], m.castIron)
  const wok = (s: Range) => {
    const middle = (s[0] + s[1]) / 2, out = d * 0.44
    b.cylinder(66, 10, [middle, out, 11], m.aluminium)
    b.cylinder(58, 10, [middle, out, 18], m.burner)
    b.cylinder(34, 4, [middle, out, 24], m.aluminium)
    b.cylinder(26, 12, [middle, out, 28], m.burner)
    b.ring(106, 6, [middle, out, 34], m.castIron, 'up')
    for (let i = 0; i < 6; i++) {
      const a = (i * Math.PI) / 3, at = (r: number): [number, number] => [middle + r * Math.cos(a), out + r * Math.sin(a)]
      b.rail(at(70), at(133), 11, [33, 46], m.castIron)
      b.cylinder(5, 28, [...at(106), 20], m.castIron)
    }
    hobKnob(middle - 63, d - 44, 6, 0.6)
  }
  const induction = (s: Range) => {
    const columns = Math.max(1, Math.round((s[1] - s[0]) / 300)), each = (s[1] - s[0]) / columns
    for (let i = 0; i < columns; i++) {
      const middle = s[0] + each * (i + 0.5)
      b.box([middle - 105, middle + 105], [34, d - 88], [6, 6.4], m.inductionZone)
    }
    const middle = (s[0] + s[1]) / 2
    b.box([middle - 125, middle + 125], [d - 68, d - 14], [6, 6.4], m.inductionControls)
  }

  switch (model) {
    case 'doors':
    case 'boiler': {
      const standing = p.elevation < 50
      if (standing) plinth()
      const bottom = standing ? 100 : 0
      body(bottom)
      if (p.kind === 'tall' || (standing && h > 1500)) {
        b.doors([bottom, h * 0.48], d, [h * 0.3, h * 0.46], true, m)
        b.doors([h * 0.48, h], d, [h * 0.5, h * 0.66], false, m)
      } else if (standing) b.doors([bottom, h], d, [Math.max(bottom + 50, h - 450), h - 40], true, m)
      else b.doors([bottom, h], d, [30, Math.min(h - 30, 430)], false, m)
      break
    }
    case 'panel':
      b.box(all, [0, d], [0, h], look.front, 1)
      break
    case 'drawers': {
      plinth()
      body(100)
      const first = (h - 100) * 0.2, rest = (h - 100 - first) / 3
      let edge = h
      for (const size of [first, rest, rest, rest]) {
        const under = look.handles ? edge : b.fingerRail(edge, d, m)
        b.box([2, w - 2], [d - 20, d], [edge - size + 2, under - 2], look.front, 2)
        if (look.handles) b.handle([w * 0.2, w * 0.8], [edge - size / 2 - 6, edge - size / 2 + 6], d, m.bar)
        edge -= size
      }
      break
    }
    case 'worktop':
      top(0, h, 0)
      break
    case 'sink': {
      const bowl = bowlOf(p)
      for (const piece of cut({ s: all, d: [0, d] }, bowl)) b.box(piece.s, piece.d, [h - 5, h + 1], m.steel)
      b.box(bowl.s, bowl.d, [0, 6], m.basin)
      b.box([bowl.s[0], bowl.s[0] + 4], bowl.d, [0, h], m.basin)
      b.box([bowl.s[1] - 4, bowl.s[1]], bowl.d, [0, h], m.basin)
      b.box(bowl.s, [bowl.d[0], bowl.d[0] + 4], [0, h], m.basin)
      b.box(bowl.s, [bowl.d[1] - 4, bowl.d[1]], [0, h], m.basin)
      const middle = (bowl.s[0] + bowl.s[1]) / 2
      b.cylinder(38, 6, [middle, (bowl.d[0] + bowl.d[1]) / 2, 8], m.black)
      for (let out = 90; out < d - 80 && w - bowl.s[1] > 150; out += 42)
        b.box([bowl.s[1] + 50, w - 40], [out, out + 8], [h, h + 4], m.steel, 2)
      tap(middle, h)
      break
    }
    case 'sinkUndermount': {
      const bowl = bowlOf(p), drainer = drainerOf(p), middle = (bowl.s[0] + bowl.s[1]) / 2
      // The stone shows above the bowl, which hangs from under it.
      const rim = h - 20, [s0, s1] = bowl.s, [d0, d1] = bowl.d
      b.box(bowl.s, bowl.d, [0, 4], m.basin)
      for (const s of [s0, s1 - 2]) b.box([s, s + 2], bowl.d, [0, rim], m.basin)
      for (const out of [d0, d1 - 2]) b.box(bowl.s, [out, out + 2], [0, rim], m.basin)
      b.cylinder(45, 3, [middle, (d0 + d1) / 2, 5], m.aluminium)
      b.cylinder(30, 3, [middle, (d0 + d1) / 2, 6], m.black)
      if (drainer) {
        const under = b.box(drainer.s, drainer.d, [h - WORKTOP_THICKNESS, h - 5.5], m.worktop)
        for (const mesh of [under, b.grooves(drainer, h, m.worktop)]) if (mesh) worldTexture(mesh, p, REPEAT.wood)
      }
      tap(middle, h)
      break
    }
    case 'hob':
      b.box(all, [0, d], [0, 10], m.steel, 3)
      // The controls are on the right as you face it.
      burners(10, [30, d - 30], w > 700 ? [0.33, 0.58, 0.83].map(s => w * s) : [w * 0.4, w * 0.78])
      for (let i = 0; i < 4; i++) hobKnob(w * 0.09, d * (0.26 + i * 0.16), 10)
      break
    case 'hobInduction':
      hobGlass(all)
      induction(all)
      break
    case 'hobTwoBurner':
      hobGlass(all)
      hobBack(all)
      gasColumn(w / 2, Math.min(106, w * 0.36), [26, d * 0.82], 6, [[d * 0.245, 46], [d * 0.655, 31]])
      for (const side of [-63, 63]) hobKnob(w / 2 + side, d - 44, 6, side < 0 ? 0.6 : 0)
      break
    case 'hobWok':
      hobGlass(all)
      hobBack(all)
      wok(all)
      break
    case 'hobMixed':
      hobGlass(all)
      wok([w * 0.66, w])
      induction([0, w * 0.66])
      break
    case 'oven':
      b.box(all, [0, d - 40], [0, h], look.carcass)
      b.box([2, w - 2], [d - 40, d - 20], [0, h - 594], look.front)
      ovenFront(h)
      break
    case 'cooker':
      b.box(all, [0, d - 40], [0, h], m.steel)
      b.box(all, [0, d - 20], [h - 20, h], m.black, 2)
      b.box([2, w - 2], [d - 40, d - 10], [60, h - 614], m.steel, 2)
      ovenFront(h - 20)
      burners(h, [40, d - 50], w > 700 ? [0.2, 0.5, 0.8].map(s => w * s) : [w * 0.28, w * 0.72])
      break
    case 'hood': {
      const canopy = Math.min(260, h * 0.5)
      b.box(all, [0, d], [0, 45], m.steel, 2)
      b.pyramid(all, [0, d], [45, 45 + canopy], 0.3, m.steel)
      b.box([w / 2 - 110, w / 2 + 110], [0, Math.min(260, d)], [canopy * 0.6, h], m.steel, 2)
      for (let i = 0; i < 5; i++) b.box([w * 0.7 + i * 18, w * 0.7 + 10 + i * 18], [d, d + 4], [17, 27], m.black)
      break
    }
    case 'hoodBox': {
      const [left, right] = [w / 2 - 171, w / 2 + 171], deep = Math.min(250, d)
      b.box(all, [0, d], [0, 46], m.brushedSteel, 2)
      b.box([w * 0.38, w * 0.62], [d - 1, d + 1], [6, 40], m.glass)
      for (let i = 0; i < 3; i++) b.box([30 + ((w - 60) / 3) * i + 4, 30 + ((w - 60) / 3) * (i + 1) - 4], [40, d - 60], [-2, 1], m.aluminium)
      for (const s of [0.2, 0.5, 0.8]) b.cylinder(28, 3, [w * s, d - 32, -1], m.white)
      b.box([left, right], [0, deep], [46, h], m.brushedSteel, 1)
      // Where the two parts of the chimney slide together.
      b.box([left - 0.5, right + 0.5], [0, deep + 0.5], [h * 0.68, h * 0.68 + 2], m.castIron)
      break
    }
    case 'duct': {
      const radius = Math.min(d, h) / 2, joints = Math.max(1, Math.round(w / 1000))
      b.cylinder(radius - 2, w, [w / 2, d / 2, h / 2], m.aluminium, 'along')
      for (let i = 0; i <= joints; i++) b.cylinder(radius, 40, [20 + ((w - 40) / joints) * i, d / 2, h / 2], m.steel, 'along')
      break
    }
    case 'fridgeFreezer': {
      b.box(all, [0, d - 20], [0, h], look.carcass)
      const split = h * 0.45
      for (const [from, to, low] of [[90, split, split * 0.5], [split, h, split + 40]]) {
        const under = look.handles || to === h ? to : b.fingerRail(to, d, m)
        b.box([2, w - 2], [d - 20, d], [from + 2, under - 2], look.front, 3)
        if (!look.handles) continue
        const at = hingeOf(p) === 'right' ? w - 45 : 45
        b.handle([at - 6, at + 6], [low, low + Math.min(500, to - low - 40)], d, m.bar)
      }
      break
    }
    case 'fridgeFreezerSteel': {
      b.box(all, [0, d - 64], [28, h], m.silverPaint, 3)
      b.box([20, w - 20], [60, d - 90], [0, 28], m.black)
      const split = h * 0.475
      for (const [from, to] of [[34, split - 4], [split + 4, h]]) {
        // The front stands proud of the door on both sides, which makes a grip all the way down.
        b.box([20, w - 20], [d - 62, d - 14], [from + 3, to - 3], m.castIron)
        b.box([0, w], [d - 16, d], [from, to], m.brushedSteel, 4)
      }
      break
    }
    case 'boilerOnView': {
      b.box(all, [8, d], [0, h], m.casing, 14)
      b.box([8, w - 8], [d - 1, d + 0.6], [h * 0.385, h * 0.385 + 3], m.controls)
      // The controls, as you face them: a display, a small dial, a clock and a button.
      const panel: Range = [h * 0.11, h * 0.28], middle = (panel[0] + panel[1]) / 2
      b.box([w * 0.2, w * 0.82], [d - 2, d + 4], panel, m.controls, 2)
      b.box([w * 0.7, w * 0.8], [d + 3, d + 5], [middle + 6, middle + 42], m.glass)
      b.cylinder(13, 12, [w * 0.6, d + 9, middle + 2], m.casing, 'out')
      b.cylinder(33, 6, [w * 0.46, d + 6, middle + 8], m.steel, 'out')
      b.cylinder(27, 3, [w * 0.46, d + 9.5, middle + 8], m.casing, 'out')
      b.cylinder(8, 6, [w * 0.3, d + 6, middle - 24], m.casing, 'out')
      // The flue, up and back through the wall.
      const flue = w * 0.4
      b.tube([[flue, 150, h - 10], [flue, 150, h + 40], [flue, 128, h + 88], [flue, 80, h + 108], [flue, 0, h + 110]], 50, m.casing)
      b.cylinder(78, 8, [flue, 4, h + 110], m.casing, 'out')
      for (const [at, radius] of [[0.16, 11], [0.33, 8], [0.5, 8], [0.67, 8], [0.84, 11]])
        b.cylinder(radius, drop, [w * at, 70, -drop / 2], m.copper)
      break
    }
    case 'dishwasher':
      plinth()
      body(100)
      b.box([2, w - 2], [d - 20, d], [102, (look.handles ? h : b.fingerRail(h, d, m)) - 2], look.front, 2)
      if (look.handles) b.handle([w * 0.15, w * 0.85], [h - 96, h - 84], d, m.bar)
      break
    case 'washer':
      b.box([2, w - 2], [20, d - 10], [10, h - 8], m.white, 8)
      b.box([40, w * 0.55], [d - 10, d - 7], [h - 130, h - 40], m.glass)
      b.cylinder(33, 28, [w * 0.72, d, h - 85], m.steel, 'out')
      b.cylinder(w * 0.29, 16, [w / 2, d - 4, h * 0.46], m.glass, 'out')
      b.ring(w * 0.3, 18, [w / 2, d - 6, h * 0.46], m.steel)
      break
    case 'table':
      b.box(all, [0, d], [h - 35, h], m.wood, 4)
      for (const s of [30, w - 80]) for (const out of [30, d - 80]) b.box([s, s + 50], [out, out + 50], [0, h - 35], m.wood, 4)
      break
    case 'chair':
      b.box(all, [0, d], [435, 470], m.wood, 8)
      for (const s of [0, w - 34]) {
        b.box([s, s + 34], [0, 34], [0, h], m.wood, 3)
        b.box([s, s + 34], [d - 34, d], [0, 435], m.wood, 3)
      }
      for (const up of [0.64, 0.78, 0.92]) b.box([20, w - 20], [8, 26], [h * up - 30, h * up + 30], m.wood, 4)
      break
  }

  if (ownTop) top(h, WORKTOP_THICKNESS, 20)

  b.group.position.set(p.x / 1000, p.elevation / 1000, -p.y / 1000)
  b.group.rotation.y = (p.rotation * Math.PI) / 180
  return b.group
}
