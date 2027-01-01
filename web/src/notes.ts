export const sections = {
  notes: 'Notes', drawings: 'Drawings', pictures: 'Pictures', photos: 'Photos', baselines: 'Baseline history',
}

/** A file kept with the kitchen. Its content is at `addressOf` it. */
export type Note = {
  name: string
  updatedAt: string
  title: string
  section: keyof typeof sections
  outOfDate: boolean
  size: number
}

export const addressOf = (note: Note) => `/api/notes/${note.name}`

/** Notes under the title of their section, in order, with the newest baseline first. */
export function bySection(notes: Note[]): { title: string; notes: Note[] }[] {
  const order = new Intl.Collator('en', { numeric: true })
  return Object.entries(sections).map(([section, title]) => ({
    title,
    notes: notes.filter(n => n.section === section)
      .sort((a, b) => order.compare(a.title, b.title) * (section === 'baselines' ? -1 : 1)),
  })).filter(s => s.notes.length)
}

const ADDRESS = '#notes'
export const noteAddress = (name?: string) => (name ? `${ADDRESS}/${name}` : ADDRESS)

/** Which note the page's address asks for: null for the list, or undefined for the planner. */
export function noteInAddress(hash: string): string | null | undefined {
  if (hash === ADDRESS) return null
  return hash.startsWith(`${ADDRESS}/`) ? hash.slice(ADDRESS.length + 1) : undefined
}

/** Where a link in a note goes. Notes link to each other by name. A link to nothing known is left as plain text. */
export function linkTo(href: string | undefined, notes: Note[]): { href?: string; target?: string; rel?: string } {
  if (href && /^https?:/.test(href)) return { href, target: '_blank', rel: 'noreferrer' }
  return notes.some(n => n.name === href) ? { href: noteAddress(href) } : {}
}
