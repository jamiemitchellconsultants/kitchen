import * as THREE from 'three'
import type { Finishes } from '../model'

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
export const REPEAT = { wood: 640, floor: 400, boards: 1400, metro: 200 }

const WORKTOPS = {
  oak: { roughness: 0.45, map: () => wood([168, 122, 74], [206, 164, 112], 16) },
  walnut: { roughness: 0.4, map: () => wood([84, 54, 33], [128, 84, 54], 16) },
  white: { roughness: 0.2, color: '#f1f0ec' },
  grey: { roughness: 0.3, color: '#8d8e8d' },
  black: { roughness: 0.18, color: '#1d1d1f' },
}
const FLOORS = {
  stoneTile: { roughness: 0.55, repeat: REPEAT.floor, map: () => tiledFloor('#b9b1a3', '#8f887c') },
  darkTile: { roughness: 0.45, repeat: REPEAT.floor, map: () => tiledFloor('#4a4b4d', '#2f3031') },
  oak: { roughness: 0.6, repeat: REPEAT.boards, map: () => wood([172, 132, 88], [204, 166, 120], 8) },
  walnut: { roughness: 0.55, repeat: REPEAT.boards, map: () => wood([88, 60, 40], [122, 86, 58], 8) },
}

export function makeMaterials(f: Finishes) {
  const plain = (color: THREE.ColorRepresentation, roughness: number, metalness = 0) =>
    new THREE.MeshStandardMaterial({ color, roughness, metalness })
  const top = WORKTOPS[f.worktop], floor = FLOORS[f.floor]
  const worktop = 'map' in top
    ? new THREE.MeshStandardMaterial({ map: top.map(), roughness: top.roughness }) : plain(top.color, top.roughness)
  return {
    doors: plain(f.doors, 0.35),
    carcass: plain(new THREE.Color(f.doors).multiplyScalar(0.82), 0.5),
    worktop,
    walls: plain(f.walls, 0.95),
    ceiling: plain('#f7f6f3', 1),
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
