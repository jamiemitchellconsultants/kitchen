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

/** A room that the iPhone app or a link asks for, as #room/{group}/{room}. Both are empty if that can't be read. */
export type RoomAsked = { groupId: string; roomId: string }

const ROOM = /^#room\/([0-9a-f-]{36})\/([0-9a-f-]{36})$/

export function roomInAddress(hash: string): RoomAsked | null {
  if (!hash.toLowerCase().startsWith('#room/')) return null
  const [, groupId = '', roomId = ''] = ROOM.exec(hash.toLowerCase()) ?? []
  return { groupId, roomId }
}

/** Where to sign in. The part after # never reaches the server by itself, so a room that is asked for is sent along. */
export function signInAddress(hash: string): string {
  const room = roomInAddress(hash)
  if (!room) return '/sign-in'
  return `/sign-in?returnUrl=${encodeURIComponent(room.groupId ? `/#room/${room.groupId}/${room.roomId}` : '/#room/')}`
}

/** What the site says about privacy. Anyone can open it. */
export const isPrivacyPage = (pathname: string) => /^\/privacy\/?$/i.test(pathname)

/** The link for an email or web address, or null for anything else. */
export const contactLink = (contact: string): string | null =>
  /^https:\/\//.test(contact) ? contact : /^[^\s@?&/:]+@[^\s@?&/:]+$/.test(contact) ? `mailto:${contact}` : null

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
