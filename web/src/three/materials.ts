import * as THREE from 'three'
import { mistAt } from '../mist'
import { frontsOf, type Finishes, type Placement } from '../model'

/** Steel brushed from top to bottom. */
const brushedSteel = () => texture(1024, c => {
  const roll = dice(23)
  c.fillStyle = '#d2d4d6'
  c.fillRect(0, 0, 1024, 1024)
  for (let i = 0; i < 14000; i++) {
    c.fillStyle = roll() > 0.5 ? 'rgb(255 255 255 / 0.03)' : 'rgb(70 74 78 / 0.02)'
    c.fillRect(roll() * 1024, roll() * 1200 - 200, 1, 120 + roll() * 500)
  }
})

/** Marks on the glass of an induction hob, drawn as you see them from the front with the controls nearest. */
function hobMarks(draw: (c: CanvasRenderingContext2D) => void) {
  return texture(512, c => {
    // The top of a box is seen from its far side, so turn it round.
    c.translate(512, 512)
    c.rotate(Math.PI)
    c.fillStyle = '#050506'
    c.fillRect(0, 0, 512, 512)
    draw(c)
  })
}

/** One induction area that runs from front to back, in four parts. */
const inductionZone = () => hobMarks(c => {
  c.fillStyle = '#8b8e92'
  for (let y = 4; y < 512; y += 6) for (let x = 4; x < 512; x += 10) if (y % 128 > 5) c.fillRect(x, y, 3, 2)
  c.fillStyle = '#e8eaec'
  for (let part = 0; part < 4; part++) c.fillRect(250, part * 128 + 62, 10, 6)
  for (const edge of [0, 508]) c.fillRect(0, edge, 512, 3)
})

const inductionControls = () => hobMarks(c => {
  c.fillStyle = '#c9ccd0'
  for (let x = 130; x < 390; x += 16) c.fillRect(x, 300, 4, 90)
  for (const x of [50, 440]) {
    c.lineWidth = 5
    c.strokeStyle = '#c9ccd0'
    c.strokeRect(x, 300, 28, 80)
  }
  c.fillStyle = '#e0261c'
  for (const x of [150, 250, 350]) c.fillRect(x, 90, 20, 90)
})

export type Materials = ReturnType<typeof makeMaterials>

function texture(size: number, draw: (c: CanvasRenderingContext2D) => void): THREE.CanvasTexture {
  const canvas = document.createElement('canvas')
  canvas.width = canvas.height = size
  draw(canvas.getContext('2d')!)
  const t = new THREE.CanvasTexture(canvas)
  t.wrapS = t.wrapT = THREE.RepeatWrapping
  t.colorSpace = THREE.SRGBColorSpace
  t.anisotropy = 8
  return t
}

/** A repeatable stand-in for Math.random, so wood looks the same every time it is drawn. */
function dice(seed: number) {
  return () => {
    seed = (seed * 16807) % 2147483647
    return seed / 2147483647
  }
}

function wood(dark: [number, number, number], light: [number, number, number], rows: number) {
  return texture(1024, c => {
    const roll = dice(7), h = 1024 / rows
    for (let r = 0; r < rows; r++) {
      // Each row starts part way through a stave and wraps, so the texture repeats without a seam.
      const start = roll() * 300
      for (let x = 0; x < 1024;) {
        const w = Math.min(1024 - x, 180 + roll() * 280), t = roll()
        const [red, green, blue] = dark.map((d, i) => Math.round(d + (light[i] - d) * t))
        c.fillStyle = `rgb(${red} ${green} ${blue})`
        for (const shift of [0, -1024]) c.fillRect(x + start + shift, r * h, w, h - 1)
        x += w
      }
    }
  })
}

const tiledFloor = (tile: string, grout: string) => texture(256, c => {
  c.fillStyle = grout
  c.fillRect(0, 0, 256, 256)
  c.fillStyle = tile
  c.fillRect(2, 2, 252, 252)
})

const metro = () => texture(512, c => {
  c.fillStyle = '#c9c5bb'
  c.fillRect(0, 0, 512, 512)
  const tile = (x: number, y: number) => {
    c.fillStyle = '#dcdad4'
    c.fillRect(x + 3, y + 3, 506, 250)
    c.fillStyle = '#f7f6f2'
    c.fillRect(x + 3, y + 3, 506, 22)
    c.fillStyle = '#efeee9'
    c.fillRect(x + 25, y + 25, 462, 206)
  }
  tile(0, 0)
  tile(-256, 256)
  tile(256, 256)
})

/** How many millimetres one repeat of each texture covers. */
export const REPEAT = { wood: 640, floor: 400, boards: 1400, resin: 4200, metro: 200 }

/** Fine-grained pale stone with a few soft veins. */
const paleStone = () => texture(1024, c => {
  const roll = dice(11)
  c.fillStyle = '#dedbd4'
  c.fillRect(0, 0, 1024, 1024)
  for (let i = 0; i < 9000; i++) {
    c.fillStyle = roll() > 0.5 ? 'rgb(255 255 255 / 0.22)' : 'rgb(150 140 125 / 0.14)'
    c.fillRect(roll() * 1024, roll() * 1024, 1 + roll() * 2, 1 + roll() * 2)
  }
  c.filter = 'blur(2px)'
  for (let i = 0; i < 9; i++) {
    const y = roll() * 1024, lean = (roll() - 0.5) * 500, bend = (roll() - 0.5) * 260
    c.strokeStyle = `rgb(150 138 120 / ${0.1 + roll() * 0.16})`
    c.lineWidth = 1 + roll() * 4
    // Drawn again above and below, so a vein that leaves one edge comes back at the other.
    for (const shift of [-1024, 0, 1024]) {
      c.beginPath()
      c.moveTo(0, y + shift)
      c.bezierCurveTo(340, y + lean + bend + shift, 680, y - lean + bend + shift, 1024, y + shift)
      c.stroke()
    }
  }
})

let resinPicture: HTMLCanvasElement | null = null

/** Dark grey resin with pale metallic mist. Kept once drawn, as it is slow to draw and every edit rebuilds the room. */
const metallicResin = () => texture(1024, c => {
  if (!resinPicture) {
    resinPicture = document.createElement('canvas')
    resinPicture.width = resinPicture.height = 1024
    const picture = resinPicture.getContext('2d')!, pixels = picture.createImageData(1024, 1024), roll = dice(31)
    const dark = [64, 67, 71], pale = [176, 180, 184]
    for (let i = 0; i < 1024 * 1024; i++) {
      const mist = mistAt((i % 1024) / 1024, Math.floor(i / 1024) / 1024), fleck = (roll() - 0.5) * (4 + mist * 10)
      for (let part = 0; part < 3; part++) pixels.data[i * 4 + part] = dark[part] + (pale[part] - dark[part]) * mist + fleck
      pixels.data[i * 4 + 3] = 255
    }
    picture.putImageData(pixels, 0, 0)
  }
  c.drawImage(resinPicture, 0, 0)
})

const WORKTOPS = {
  oak: { roughness: 0.45, map: () => wood([168, 122, 74], [206, 164, 112], 16) },
  walnut: { roughness: 0.4, map: () => wood([84, 54, 33], [128, 84, 54], 16) },
  white: { roughness: 0.2, color: '#f1f0ec' },
  grey: { roughness: 0.3, color: '#8d8e8d' },
  black: { roughness: 0.18, color: '#1d1d1f' },
  paleStone: { roughness: 0.5, map: paleStone },
}
const FLOORS = {
  stoneTile: { roughness: 0.55, repeat: REPEAT.floor, map: () => tiledFloor('#b9b1a3', '#8f887c') },
  darkTile: { roughness: 0.45, repeat: REPEAT.floor, map: () => tiledFloor('#4a4b4d', '#2f3031') },
  oak: { roughness: 0.6, repeat: REPEAT.boards, map: () => wood([172, 132, 88], [204, 166, 120], 8) },
  walnut: { roughness: 0.55, repeat: REPEAT.boards, map: () => wood([88, 60, 40], [122, 86, 58], 8) },
  metallicResin: { roughness: 0.28, repeat: REPEAT.resin, map: metallicResin },
}

export function makeMaterials(f: Finishes) {
  const plain = (color: THREE.ColorRepresentation, roughness: number, metalness = 0) =>
    new THREE.MeshStandardMaterial({ color, roughness, metalness })
  // At full strength, the sun and a bright room reflected at a low angle turn black glass white.
  const glass = (look: THREE.MeshPhysicalMaterialParameters) =>
    new THREE.MeshPhysicalMaterial({ roughness: 0.2, specularIntensity: 0.18, ...look })
  const top = WORKTOPS[f.worktop], floor = FLOORS[f.floor]
  const worktop = 'map' in top
    ? new THREE.MeshStandardMaterial({ map: top.map(), roughness: top.roughness }) : plain(top.color, top.roughness)
  const front = (colour: string) => f.sheen === 'gloss'
    ? new THREE.MeshPhysicalMaterial({ color: colour, roughness: 0.05, ior: 2.2, envMapIntensity: 0.5 }) : plain(colour, 0.35)
  const inside = (colour: string) => plain(new THREE.Color(colour).multiplyScalar(f.sheen === 'gloss' ? 0.95 : 0.82), 0.5)
  const colours = { base: f.doors, wall: f.wallDoors ?? f.doors }
  const baseFront = front(colours.base), wallFront = front(colours.wall)
  const baseCarcass = inside(colours.base), wallCarcass = inside(colours.wall)
  return {
    baseFront, wallFront, baseCarcass, wallCarcass,
    /** Shiny enough to show the room in. */
    mirrors: f.sheen === 'gloss' ? [baseFront, wallFront] : [],
    /** What to make a unit's doors and sides from, and whether it has handles. */
    unit(p: Placement) {
      const look = frontsOf(p, f), base = look.colour === colours.base
      return { front: base ? baseFront : wallFront, carcass: base ? baseCarcass : wallCarcass, handles: look.handles }
    },
    worktop,
    walls: plain(f.walls, 0.95),
    // Satin white. The glow stands in for light bouncing up off the room, which isn't worked out.
    ceiling: new THREE.MeshStandardMaterial({ color: '#ffffff', roughness: 0.42, emissive: '#ffffff', emissiveIntensity: 0.22 }),
    floor: new THREE.MeshStandardMaterial({ map: floor.map(), roughness: floor.roughness }),
    floorRepeat: floor.repeat,
    splashback: f.splashback === 'none' ? null
      : f.splashback === 'worktop' ? worktop : new THREE.MeshStandardMaterial({ map: metro(), roughness: 0.25 }),
    splashbackRepeat: f.splashback === 'worktop' ? REPEAT.wood : REPEAT.metro,
    white: plain('#f4f4f2', 0.4),
    steel: plain('#b9bbbe', 0.35, 0.8),
    bar: plain('#8f8b85', 0.35, 0.85),
    basin: plain('#8a8c90', 0.45, 0.6),
    black: plain('#101012', 0.25),
    glass: plain('#08080a', 0.08),
    hobGlass: glass({ color: '#0a0b0d' }),
    castIron: plain('#353a3e', 0.65, 0.3),
    burner: plain('#16181a', 0.45, 0.5),
    brushedSteel: new THREE.MeshStandardMaterial({ map: brushedSteel(), roughness: 0.34, metalness: 0.75, envMapIntensity: 1.5 }),
    copper: plain('#b9754b', 0.35, 0.8),
    casing: plain('#f6f5f1', 0.35),
    controls: plain('#dedbd2', 0.5),
    silverPaint: plain('#a6a8ab', 0.5, 0.2),
    aluminium: plain('#c3c6ca', 0.3, 0.9),
    inductionZone: glass({ map: inductionZone() }),
    inductionControls: glass({ map: inductionControls() }),
    wood: plain('#6b4a33', 0.6),
  }
}

export function disposeMaterials(m: Materials) {
  for (const value of Object.values(m)) {
    if (value instanceof THREE.MeshStandardMaterial) {
      value.map?.dispose()
      value.dispose()
    }
  }
}
