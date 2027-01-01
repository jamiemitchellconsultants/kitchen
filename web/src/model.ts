// The format in docs/room-format.md. Every length is in whole millimetres.

export type Corner = { x: number; y: number }
export type Opening = {
  kind: 'door' | 'window' | 'opening'
  wall: number
  offset: number
  width: number
  height: number
  sill: number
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
  | 'doors' | 'drawers' | 'worktop' | 'sink' | 'hob' | 'hobInduction' | 'hobTwoBurner' | 'hobWok' | 'hobMixed' | 'oven' | 'cooker' | 'hood'
  | 'fridgeFreezer' | 'fridgeFreezerSteel' | 'dishwasher' | 'washer' | 'boiler' | 'table' | 'chair'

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
  /** The real product chosen, as it was when chosen. */
  product?: { name: string; price?: number; url?: string }
}

export type Finishes = {
  doors: string
  worktop: 'oak' | 'walnut' | 'white' | 'grey' | 'black' | 'paleStone'
  walls: string
  floor: 'stoneTile' | 'darkTile' | 'oak' | 'walnut'
  splashback: 'none' | 'metroTile' | 'worktop'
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

/** Units that stand on the floor and have a worktop drawn on them. */
export const hasWorktop = (p: Placement) =>
  p.kind === 'base' || ['oven', 'dishwasher', 'washer'].includes(modelOf(p))

/** Sinks and hobs are set into the worktop and unit beneath them. */
export const isInset = (p: Placement) => modelOf(p) === 'sink' || modelOf(p).startsWith('hob')
