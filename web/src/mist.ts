/** A fixed pseudo-random number for a point on a grid. */
function at(ix: number, iy: number, seed: number) {
  let h = Math.imul(ix, 374761393) ^ Math.imul(iy, 668265263) ^ Math.imul(seed, 1274126177)
  h = Math.imul(h ^ (h >>> 13), 1103515245)
  return ((h ^ (h >>> 16)) >>> 0) / 4294967295
}

const ease = (t: number) => t * t * (3 - 2 * t)
const between = (v: number, low: number, high: number) => Math.min(1, Math.max(0, (v - low) / (high - low)))
const wrap = (i: number, n: number) => ((i % n) + n) % n

/** Smooth noise from 0 to 1, with `cells` bumps before it repeats. */
function noise(x: number, y: number, cells: number, seed: number) {
  const ix = Math.floor(x * cells), iy = Math.floor(y * cells)
  const [tx, ty] = [ease(x * cells - ix), ease(y * cells - iy)]
  const corner = (dx: number, dy: number) => at(wrap(ix + dx, cells), wrap(iy + dy, cells), seed)
  const top = corner(0, 0) + (corner(1, 0) - corner(0, 0)) * tx
  const bottom = corner(0, 1) + (corner(1, 1) - corner(0, 1)) * tx
  return top + (bottom - top) * ty
}

function cloud(x: number, y: number, cells: number, seed: number) {
  let sum = 0, size = 0.5
  for (let layer = 0; layer < 5; layer++) {
    sum += noise(x, y, cells << layer, seed + layer) * size
    size /= 2
  }
  return sum / 0.96875
}

/** How much pale mist there is in a resin floor, from 0 to 1. It repeats every 1 in both directions. */
export function mistAt(x: number, y: number) {
  // Bending the clouds by other clouds draws them out into wisps, as poured resin does.
  const bendX = cloud(x, y, 4, 11) - 0.5, bendY = cloud(x, y, 4, 29) - 0.5
  const [u, v] = [x + bendX * 0.5, y + bendY * 0.5]
  const haze = ease(between(cloud(u, v, 5, 47), 0.46, 0.86))
  const wisp = between(1 - Math.abs(cloud(u, v, 6, 83) - 0.5) * 6, 0, 1) ** 2
  return Math.min(1, haze * 0.8 + wisp * (0.05 + haze * 0.25))
}
