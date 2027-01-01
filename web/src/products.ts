import { catalogue, makePlacement, type Item } from './catalogue'
import { hingeOf, isHood, isInset, modelOf, type Placement, type Product, type ProductDetails } from './model'

/** Units are made a little narrower than the space they fill, and have feet that take up small differences. */
const SIDE_GAP = 12
const FEET = 30

/** The first of these to match a product's name says what it is. Cabinets come first, as in "sink base unit". */
const words: [RegExp, string][] = [
  [/\b(drawer|pan)\b.*\b(unit|cabinet|base|pack)\b|\b(unit|cabinet)\b.*\bdrawers\b/, 'Drawers'],
  [/\bboiler\b.*\b(cupboard|cabinet|housing|unit)\b/, 'Boiler cupboard'],
  [/\bboiler\b/, 'Boiler'],
  [/\b(tall|larder|tower|high cabinet|housing)\b/, 'Tall larder'],
  [/\bwall\b.*\b(unit|cabinet|cupboard)\b/, 'Wall unit'],
  [/\b(base|floor|corner)\b.*\b(unit|cabinet|cupboard)\b|\b(unit|cabinet) for (a )?sink\b/, 'Base unit'],
  [/\b(steel|inox|silver)\b.*\bfridge\b|\bfridge\b.*\b(steel|inox|silver)\b/, 'Steel fridge freezer'],
  [/\b(fridge|freezer|refrigerator)\b/, 'Fridge freezer'],
  [/\bdishwasher\b/, 'Dishwasher'],
  [/\b(washing machine|washer|dryer)\b/, 'Washing machine'],
  [/\bbox\b.*\bhood\b/, 'Box hood'],
  [/\b(hood|extractor)\b/, 'Hood'],
  [/\bcooker\b/, 'Cooker'],
  [/\b(mixed|dual)[- ]fuel\b|\bgas (and|&|\+|on) induction\b|\binduction (and|&|\+) gas\b/, 'Gas and induction hob'],
  [/\binduction\b/, 'Induction hob'],
  [/\bdomino\b.*\bwok\b|\bwok\b.*\bdomino\b/, 'Wok burner'],
  [/\bdomino\b.*\bgas\b|\bgas\b.*\bdomino\b/, 'Two-burner gas hob'],
  [/\b(hob|cooktop)\b/, 'Hob'],
  [/\b(oven|microwave)\b/, 'Oven'],
  [/\bunder-?mount(ed)?\b.*\bsink\b|\bsink\b.*\bunder-?mount(ed)?\b/, 'Undermounted sink'],
  [/\bsink\b/, 'Sink'],
  [/\b(worktop|work surface|countertop)\b/, 'Worktop'],
  [/\b(table)\b/, 'Table'],
  [/\b(chair|stool)\b/, 'Chair'],
  [/\b(unit|cabinet|cupboard)\b/, 'Base unit'],
]

/** What a product looks like from its name, or null if the name doesn't say. */
export function guessItem(name: string): Item | null {
  const found = words.find(([pattern]) => pattern.test(name.toLowerCase()))
  return found ? catalogue.find(i => i.name === found[1])! : null
}

export const itemFor = (p: Pick<Product, 'kind' | 'model'>) => catalogue.find(i => i.kind === p.kind && i.model === p.model)

/** What's still needed before a product can be drawn. */
export const missing = (d: ProductDetails) =>
  ([['name', 'name'], ['width', 'width'], ['depth', 'depth'], ['height', 'height'], ['price', 'price']] as const)
    .filter(([key]) => d[key] === undefined).map(([, label]) => label)

/** Adds a product to a design, in the middle of the room. */
export function placeProduct(product: Product, at: { x: number; y: number }, existing: Placement[], ceiling: number): Placement {
  const item = itemFor(product) ?? catalogue[0]
  const width = item.widths.filter(w => w >= product.width).sort((a, b) => a - b)[0] ?? product.width
  return fit(product, makePlacement({ ...item, kind: product.kind, model: product.model }, width, at, existing, ceiling))
}

/** Puts a product where a unit is now, with its back against the same wall. */
export function replaceWith(product: Product, unit: Placement, existing: Placement[], ceiling: number): Placement {
  const same = unit.kind === product.kind && modelOf(unit) === product.model
  const placed = placeProduct(product, unit, existing, ceiling)
  const slot = same ? unit : { ...placed, x: unit.x, y: unit.y, rotation: unit.rotation }
  if (unit.hinge && hingeOf(placed)) slot.hinge = unit.hinge
  const sized = fit(product, slot)
  const forward = (sized.depth - unit.depth) / 2, angle = (unit.rotation * Math.PI) / 180
  return { ...sized, x: Math.round(unit.x - forward * Math.sin(angle)), y: Math.round(unit.y + forward * Math.cos(angle)) }
}

/**
 * Gives a product the space it takes up in the kitchen. A built-in oven is smaller than the gap it goes in, and
 * the worktop has to stay level, so small differences keep the size of the slot.
 */
function fit(product: Product, slot: Placement): Placement {
  const builtUnder = ['oven', 'dishwasher', 'washer'].includes(product.model)
  const near = (size: number, space: number, slack: number) => (size <= space && space - size <= slack ? space : size)
  let { width, depth, height } = product
  if (builtUnder) {
    width = near(width, slot.width, SIDE_GAP)
    depth = Math.max(depth, slot.depth)
    height = Math.max(height, slot.height)
  } else if (product.kind === 'base') {
    height = Math.abs(height - slot.height) <= FEET ? slot.height : height
  } else if (isInset(slot) || isHood(product.model)) {
    // A hood's chimney is cut to reach the ceiling, and the height given for a sink or hob is the part below the worktop.
    height = slot.height
  }
  return {
    ...slot, width, depth, height, label: product.name,
    product: { name: product.name, price: product.price, url: product.url },
  }
}

const pounds = new Intl.NumberFormat('en-GB', { style: 'currency', currency: 'GBP' })
export const money = (amount: number) => pounds.format(amount).replace(/\.00$/, '')

/** The shop a link goes to, such as "shop.co.uk". */
export function shopOf(url?: string): string | null {
  try {
    return url ? new URL(url).hostname.replace(/^www\d?\./, '') : null
  } catch {
    return null
  }
}
