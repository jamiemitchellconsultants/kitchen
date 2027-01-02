// The format in docs/room-format.md. Every length is in whole millimetres.

export type Corner = { x: number; y: number }
export type Opening = {
  kind: 'door' | 'window' | 'opening'
  wall: number
  offset: number
  width: number
  height: number
  sill: number
  /** The side a door is hinged, seen from inside the room. */
  hinge?: 'left' | 'right'
}
export type ServicePoint = { kind: string; x: number; y: number; height: number }
export type Room = {
  name: string
  source: 'sample' | 'measured' | 'scanned'
  ceilingHeight: number
  corners: Corner[]
  openings: Opening[]
  services: ServicePoint[]
}

export type UnitKind = 'base' | 'wall' | 'tall' | 'worktop' | 'appliance'
export type UnitModel =
  | 'doors' | 'drawers' | 'worktop' | 'sink' | 'sinkUndermount' | 'hob' | 'hobInduction' | 'hobTwoBurner' | 'hobWok' | 'hobMixed' | 'oven' | 'cooker' | 'hood' | 'hoodBox' | 'duct'
  | 'fridgeFreezer' | 'fridgeFreezerSteel' | 'dishwasher' | 'washer' | 'boiler' | 'boilerOnView' | 'table' | 'chair' | 'cutOut' | 'panel'

/** The side a door is hinged as you face it. `both` is a pair that opens from the middle. */
export type Hinge = 'left' | 'right' | 'both'

export type Placement = {
  kind: UnitKind
  label: string
  width: number
  depth: number
  height: number
  x: number
  y: number
  elevation: number
  rotation: number
  model?: UnitModel
  hinge?: Hinge
  /** The radius where a worktop's edges turn into a round cut-out. */
  rounding?: number
  /** The radius of a worktop's front corners, as you face it. */
  frontCorners?: { left?: number; right?: number }
  /** The real product chosen, as it was when chosen. */
  product?: { name: string; price?: number; url?: string }
}

export type Finishes = {
  doors: string
  worktop: 'oak' | 'walnut' | 'white' | 'grey' | 'black' | 'paleStone'
  walls: string
  floor: 'stoneTile' | 'darkTile' | 'oak' | 'walnut' | 'metallicResin'
  splashback: 'none' | 'metroTile' | 'worktop'
  /** The colour of wall units, if it isn't the same as `doors`. */
  wallDoors?: string
  sheen?: 'satin' | 'gloss'
  handles?: 'bar' | 'none'
}

/** A locked option can be copied or unlocked, but not changed or deleted. */
export type DesignOption = { name: string; notes: string; placements: Placement[]; finishes?: Finishes; locked?: boolean }

/** A real product. The price is in pounds. */
export type Product = {
  name: string
  kind: UnitKind
  model: UnitModel
  width: number
  depth: number
  height: number
  price?: number
  url?: string
  image?: string
}

/** What could be read from a shop's page. */
export type ProductDetails = Partial<Omit<Product, 'kind' | 'model'>>

export type StoredProduct = { id: string; updatedAt: string; product: Product }
export type StoredRoom = { id: string; updatedAt: string; room: Room }
export type StoredOption = { id: string; roomId: string; updatedAt: string; option: DesignOption }

/** A room with all its options, as exported and imported. */
export type KitchenFile = { room: Room; options: DesignOption[] }

export const WORKTOP_THICKNESS = 40

export const defaultFinishes: Finishes = {
  doors: '#f2f2ee', worktop: 'oak', walls: '#e9e4da', floor: 'stoneTile', splashback: 'metroTile',
}

export const modelOf = (p: Placement): UnitModel =>
  p.model ?? (p.kind === 'worktop' ? 'worktop' : 'doors')

/** How a unit's doors are hinged, or null if it has none that can be either way round. */
export function hingeOf(p: Placement): Hinge | null {
  const model = modelOf(p)
  if (model === 'fridgeFreezer' || model === 'fridgeFreezerSteel') return p.hinge ?? 'left'
  if (model !== 'doors' && model !== 'boiler') return null
  return p.hinge ?? (p.width > 650 ? 'both' : 'left')
}

/** How a unit's doors and drawers look. */
export function frontsOf(p: Placement, f: Finishes) {
  const upper = p.kind === 'wall' || modelOf(p) === 'boiler'
  return { colour: (upper && f.wallDoors) || f.doors, gloss: f.sheen === 'gloss', handles: f.handles !== 'none' }
}

/** Units that stand on the floor and have a worktop drawn on them. */
export const hasWorktop = (p: Placement) =>
  (p.kind === 'base' && modelOf(p) !== 'panel') || ['oven', 'dishwasher', 'washer'].includes(modelOf(p))

export const isHood = (model: UnitModel) => model === 'hood' || model === 'hoodBox'

/** Sinks, hobs and round cut-outs are set into the worktop and unit beneath them. */
export const isInset = (p: Placement) => /^(sink|hob|cutOut)/.test(modelOf(p))
