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

/** Invitations have one page. A token that is left in the tab shows nothing anywhere else. */
export const isInvitePage = (pathname: string) => pathname === '/invite'

/** The token of an invitation, which is after the # so that it is never sent to the server by itself. */
export const tokenInAddress = ({ pathname, hash }: { pathname: string; hash: string }): string | null =>
  (isInvitePage(pathname) && hash.slice(1)) || null

/** If the address is marked as coming back from a sign-in that failed, gives it without the mark. */
export function failedSignIn(address: string): string | null {
  const url = new URL(address)
  if (url.searchParams.get('signIn') !== 'failed') return null
  url.searchParams.delete('signIn')
  return url.pathname + url.search + url.hash
}
