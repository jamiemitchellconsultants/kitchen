import { useEffect, useImperativeHandle, useRef, type Ref } from 'react'
import * as THREE from 'three'
import { OrbitControls } from 'three/examples/jsm/controls/OrbitControls.js'
import { RoomEnvironment } from 'three/examples/jsm/environments/RoomEnvironment.js'
import { fromWall, wallsOf } from './geometry'
import type { DesignOption, Room } from './model'
import { buildRoom, type Built } from './three/room'

/** Lets two views share one camera, so that options are compared from the same place. */
export class CameraLink {
  private views = new Set<(from: THREE.PerspectiveCamera, target: THREE.Vector3) => void>()
  join(view: (from: THREE.PerspectiveCamera, target: THREE.Vector3) => void) {
    this.views.add(view)
    return () => { this.views.delete(view) }
  }
  moved(by: unknown, camera: THREE.PerspectiveCamera, target: THREE.Vector3) {
    for (const view of this.views) if (view !== by) view(camera, target)
  }
}

export type Viewpoint = 'overview' | 'doorway' | 'middle'
export type View3DHandle = { look: (from: Viewpoint) => void; picture: () => Promise<Blob | null> }

type Props = {
  room: Room
  option: DesignOption
  selected?: number | null
  onSelect?: (placement: number | null) => void
  hideWallUnits: boolean
  link: CameraLink
  ref?: Ref<View3DHandle>
}

export function View3D({ room, option, selected = null, onSelect, hideWallUnits, link, ref }: Props) {
  const host = useRef<HTMLDivElement>(null)
  const stage = useRef<Stage | null>(null)
  const select = useRef(onSelect)
  select.current = onSelect

  useEffect(() => {
    const s = new Stage(host.current!, link, i => select.current?.(i))
    stage.current = s
    return () => { s.dispose(); stage.current = null }
  }, [link])

  useEffect(() => { stage.current?.show(room, option) }, [room, option])
  useEffect(() => { stage.current?.mark(selected, hideWallUnits) }, [room, option, selected, hideWallUnits])
  useEffect(() => { stage.current?.look('overview') }, [room])

  useImperativeHandle(ref, () => ({
    look: from => stage.current?.look(from),
    picture: () => stage.current?.picture() ?? Promise.resolve(null),
  }), [])

  return <div className="view3d" ref={host} />
}

/** The three.js side: one renderer, drawn only when something changes. */
class Stage {
  private readonly renderer = new THREE.WebGLRenderer({ antialias: true })
  private readonly scene = new THREE.Scene()
  private readonly camera = new THREE.PerspectiveCamera(45, 1, 0.03, 60)
  private readonly controls: OrbitControls
  private readonly outline = new THREE.BoxHelper(new THREE.Object3D(), '#1f6feb')
  private readonly sun = new THREE.DirectionalLight('#fff6e9', 1.35)
  private readonly lamp = new THREE.PointLight('#fff6ea', 2, 0, 1.5)
  private readonly environment: THREE.WebGLRenderTarget
  private readonly reflections = new THREE.WebGLCubeRenderTarget(512, { type: THREE.HalfFloatType })
  private readonly resize: ResizeObserver
  private readonly leave: () => void
  private built: Built | null = null
  private room: Room | null = null
  private frame = 0

  constructor(host: HTMLElement, private readonly link: CameraLink, select: (i: number | null) => void) {
    const { renderer, scene, camera } = this
    renderer.setPixelRatio(Math.min(2, window.devicePixelRatio))
    renderer.shadowMap.enabled = true
    renderer.shadowMap.type = THREE.PCFShadowMap
    renderer.toneMapping = THREE.NeutralToneMapping
    host.append(renderer.domElement)

    scene.background = new THREE.Color('#e8edf1')
    const pmrem = new THREE.PMREMGenerator(renderer)
    this.environment = pmrem.fromScene(new RoomEnvironment(), 0.04)
    pmrem.dispose()
    scene.environment = this.environment.texture
    scene.environmentIntensity = 0.5
    scene.add(new THREE.HemisphereLight('#ffffff', '#f4f1ea', 0.55))
    this.sun.castShadow = true
    this.sun.shadow.mapSize.set(2048, 2048)
    this.sun.shadow.radius = 5
    this.sun.shadow.normalBias = 0.02
    this.outline.visible = false
    scene.add(this.sun, this.sun.target, this.lamp, this.outline)

    this.controls = new OrbitControls(camera, renderer.domElement)
    this.controls.minDistance = 0.05
    this.controls.maxDistance = 20
    this.controls.addEventListener('change', this.moved)
    this.leave = link.join(this.follow)

    let down = { x: 0, y: 0 }
    renderer.domElement.addEventListener('pointerdown', e => { down = { x: e.clientX, y: e.clientY } })
    renderer.domElement.addEventListener('click', e => {
      if (Math.hypot(e.clientX - down.x, e.clientY - down.y) < 5) select(this.pick(e))
    })

    this.resize = new ResizeObserver(() => {
      const { clientWidth: w, clientHeight: h } = host
      if (!w || !h) return
      renderer.setSize(w, h)
      camera.aspect = w / h
      camera.updateProjectionMatrix()
      this.draw()
    })
    this.resize.observe(host)
  }

  show(room: Room, option: DesignOption) {
    if (this.built) {
      this.scene.remove(this.built.group)
      this.built.dispose()
    }
    this.room = room
    this.built = buildRoom(room, option)
    this.scene.add(this.built.group)

    const box = new THREE.Box3().setFromObject(this.built.group), middle = box.getCenter(new THREE.Vector3())
    const size = box.getSize(new THREE.Vector3()).length()
    this.sun.position.set(middle.x + size * 0.45, size * 1.1, middle.z + size * 0.35)
    this.sun.target.position.copy(middle)
    const shadow = this.sun.shadow.camera
    shadow.left = shadow.bottom = -size * 0.6
    shadow.right = shadow.top = size * 0.6
    shadow.far = size * 3
    shadow.updateProjectionMatrix()
    this.lamp.position.set(middle.x, room.ceilingHeight / 1000 - 0.25, middle.z)
    this.reflect(this.built.mirrors, new THREE.Vector3(middle.x, 1.3, middle.z))
    this.draw()
  }

  /** Takes a picture all round the room, for high gloss fronts to show. */
  private reflect(mirrors: THREE.MeshStandardMaterial[], from: THREE.Vector3) {
    if (!mirrors.length) return
    const camera = new THREE.CubeCamera(0.05, 20, this.reflections), marked = this.outline.visible
    camera.position.copy(from)
    this.outline.visible = false
    camera.update(this.renderer, this.scene)
    this.outline.visible = marked
    for (const mirror of mirrors) mirror.envMap = this.reflections.texture
  }

  mark(selected: number | null, hideWallUnits: boolean) {
    if (!this.built) return
    for (const unit of this.built.wallUnits) unit.visible = !hideWallUnits
    const unit = selected === null ? undefined : this.built.units[selected]
    this.outline.visible = !!unit?.visible
    if (unit) this.outline.setFromObject(unit)
    this.draw()
  }

  look(from: Viewpoint) {
    if (!this.room) return
    const { corners, ceilingHeight, openings } = this.room
    const xs = corners.map(c => c.x), ys = corners.map(c => c.y)
    const [x0, x1, y0, y1] = [Math.min(...xs), Math.max(...xs), Math.min(...ys), Math.max(...ys)]
    const centre = { x: (x0 + x1) / 2, y: (y0 + y1) / 2 }
    const place = (p: { x: number; y: number }, h: number) => new THREE.Vector3(p.x / 1000, h / 1000, -p.y / 1000)
    const size = Math.max(x1 - x0, y1 - y0, ceilingHeight)

    if (from === 'overview') {
      this.camera.fov = 40
      this.camera.position.copy(place({ x: centre.x + size * 0.35, y: centre.y + size * 1.1 }, size * 1.55))
      this.controls.target.copy(place(centre, ceilingHeight * 0.4))
      this.fit(corners.flatMap(c => [place(c, 0), place(c, ceilingHeight)]))
    } else {
      const door = openings.find(o => o.kind === 'door') ?? openings.find(o => o.kind === 'opening')
      const eye = from === 'doorway' && door
        ? fromWall(wallsOf(this.room)[door.wall], door.offset + door.width / 2, 50)
        : { x: centre.x, y: centre.y + (y1 - y0) * 0.3 }
      this.camera.fov = 75
      this.camera.position.copy(place(eye, 1600))
      const ahead = from === 'doorway' ? centre : { x: centre.x, y: y0 }
      // Turn on the spot rather than circle the room, by keeping what you look at close.
      const direction = place(ahead, 1150).sub(this.camera.position).normalize().multiplyScalar(0.3)
      this.controls.target.copy(this.camera.position).add(direction)
    }
    this.camera.updateProjectionMatrix()
    this.controls.update()
    this.moved()
  }

  /** Moves the camera straight back until every point is in view. */
  private fit(points: THREE.Vector3[]) {
    const { camera, controls } = this
    const away = camera.position.clone().sub(controls.target).normalize()
    camera.updateProjectionMatrix()
    for (let distance = 1; distance < 50; distance *= 1.05) {
      camera.position.copy(controls.target).addScaledVector(away, distance)
      camera.lookAt(controls.target)
      camera.updateMatrixWorld()
      const inView = (v: THREE.Vector3) => v.z < 1 && Math.abs(v.x) < 0.96 && Math.abs(v.y) < 0.94
      if (points.every(point => inView(point.clone().project(camera)))) return
    }
  }

  picture(): Promise<Blob | null> {
    const shown = this.outline.visible
    this.outline.visible = false
    this.renderer.render(this.scene, this.camera)
    const result = new Promise<Blob | null>(done => this.renderer.domElement.toBlob(done, 'image/png'))
    this.outline.visible = shown
    this.draw()
    return result
  }

  dispose() {
    cancelAnimationFrame(this.frame)
    this.leave()
    this.resize.disconnect()
    this.controls.dispose()
    this.built?.dispose()
    this.outline.dispose()
    this.environment.dispose()
    this.reflections.dispose()
    this.renderer.dispose()
    this.renderer.domElement.remove()
  }

  private readonly moved = () => {
    this.link.moved(this.follow, this.camera, this.controls.target)
    this.draw()
  }

  private readonly follow = (from: THREE.PerspectiveCamera, target: THREE.Vector3) => {
    this.camera.position.copy(from.position)
    this.camera.fov = from.fov
    this.camera.updateProjectionMatrix()
    this.controls.target.copy(target)
    this.camera.lookAt(target)
    this.draw()
  }

  private draw() {
    cancelAnimationFrame(this.frame)
    this.frame = requestAnimationFrame(() => this.renderer.render(this.scene, this.camera))
  }

  private pick(e: MouseEvent): number | null {
    if (!this.built) return null
    const r = this.renderer.domElement.getBoundingClientRect()
    const ray = new THREE.Raycaster()
    ray.setFromCamera(new THREE.Vector2(((e.clientX - r.left) / r.width) * 2 - 1, 1 - ((e.clientY - r.top) / r.height) * 2), this.camera)
    let hit: THREE.Object3D | null = ray.intersectObjects(this.built.units.filter(u => u.visible), true)[0]?.object ?? null
    while (hit && hit.userData.placement === undefined) hit = hit.parent
    return hit ? (hit.userData.placement as number) : null
  }
}
