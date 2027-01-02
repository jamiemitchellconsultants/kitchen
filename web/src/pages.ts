export type Page = { page: 'planner' } | { page: 'notes'; note: string | null } | { page: 'people' } | { page: 'admin' }

const NOTES = '#notes'
export const noteAddress = (name?: string) => (name ? `${NOTES}/${name}` : NOTES)

/** Which page the part of the address after # asks for. A note of null is the list of them. */
export function pageInAddress(hash: string): Page {
  if (hash === '#people') return { page: 'people' }
  if (hash === '#admin') return { page: 'admin' }
  if (hash === NOTES) return { page: 'notes', note: null }
  if (hash.startsWith(`${NOTES}/`)) return { page: 'notes', note: hash.slice(NOTES.length + 1) || null }
  return { page: 'planner' }
}
