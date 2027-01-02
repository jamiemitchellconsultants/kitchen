import { createContext, useCallback, useContext, useEffect, useMemo, useRef, useState, useSyncExternalStore, type ReactNode } from 'react'
import { accountApi, kitchenApi, ServerError, SignedOutError, type KitchenApi, type Look, type Me, type Membership, type PageOf, type Role, type SiteDetails } from './api'
import type { RoomAsked } from './pages'
import type { Saving } from './saving'

export type Group = Membership & { canEdit: boolean; api: KitchenApi }

/** Tells the person what went wrong. A message replaces the one before it that is `about` the same thing. */
export type OnError = (why: Error | string, about?: string) => void

export const canEdit = (role: Role) => role !== 'view'

/** The group that was open last time, if they are still in it. */
export const groupToShow = (groups: Membership[], remembered: string | null): Membership | null =>
  groups.find(g => g.id === remembered) ?? groups[0] ?? null

/** Whether a room that the address asks for is there, in a group of theirs. Throws when the server couldn't say. */
export async function canOpenRoom({ id, groups }: Me, { groupId, roomId }: RoomAsked): Promise<boolean> {
  if (!groups.some(g => g.id === groupId)) return false
  try {
    return (await kitchenApi(groupId, id).rooms()).some(r => r.id === roomId)
  } catch (e) {
    // They have just left the group, or it has gone.
    if (e instanceof ServerError && e.status === 404) return false
    throw e
  }
}

/** What someone signed in gets. With no group there is nothing to plan, so an admin goes straight to theirs. */
export const signedInScreen = ({ admin, groups }: Pick<Me, 'admin' | 'groups'>): 'group' | 'admin' | 'noGroup' =>
  groups.length ? 'group' : admin ? 'admin' : 'noGroup'

/** What someone who opened an invitation can do next. */
export function inviteStep(me: Me | null, look: Look): 'dead' | 'signIn' | 'nameGroup' | 'join' | 'member' {
  if (look.state !== 'open') return 'dead'
  if (!me) return 'signIn'
  if (!look.group) return 'nameGroup'
  return me.groups.some(g => g.id === look.group!.id) ? 'member' : 'join'
}

export type InviteNext =
  /** Try to accept it, in case it was this person who used it. Only accepting can tell. */
  | { to: 'accept' }
  | { to: 'show'; look: Look }
  /** They are in it, and the link has done its work. */
  | { to: 'group'; groupId: string }
  /** It changed since it was looked at, and looking says how. */
  | { to: 'lookAgain' }
  | { to: 'signIn' }
  | { to: 'say'; problem: string }
  | { to: 'noLink' }

/** What follows from looking at a link, and from accepting it if that has been tried. */
export function inviteNext(look: Look, isSignedIn: boolean, accepted?: { group: { id: string } } | Error): InviteNext {
  if (!accepted) return look.state === 'used' && isSignedIn ? { to: 'accept' } : { to: 'show', look }
  if (!(accepted instanceof Error)) return { to: 'group', groupId: accepted.group.id }
  if (accepted instanceof SignedOutError) return { to: 'signIn' }
  if (accepted instanceof ServerError && [404, 409].includes(accepted.status)) return look.state === 'open' ? { to: 'lookAgain' } : { to: 'show', look }
  return { to: 'say', problem: accepted.message }
}

/** Finds out what a link is good for, without using it up. */
export async function openInvitation(token: string | null, person?: string): Promise<InviteNext> {
  if (!token) return { to: 'noLink' }
  try {
    const look = await accountApi.look(token, person)
    const next = inviteNext(look, person !== undefined)
    return next.to === 'accept' ? inviteNext(look, true, await accountApi.accept(token, person!).catch((e: Error) => e)) : next
  } catch (e) {
    return { to: 'say', problem: (e as Error).message }
  }
}

/**
 * Whether to offer a link again, by what it was when it was last looked at. null is before that. The token is kept even
 * if not, so that the page can still say what is wrong with it.
 */
export const mayStillWork = (state: Look['state'] | null, isSignedIn: boolean) =>
  state === null || state === 'open' || (state === 'used' && !isSignedIn)

export const inviteLink = (origin: string, token: string) => `${origin}/invite#${token}`

type Session = {
  me: Me
  saving: Saving
  /** Goes up each time the server says again who is signed in. */
  checks: number
  /** Asks the server again, after something that changes their groups or what they can do. */
  refresh: () => Promise<void>
  signOut: () => void
  /** This tab holds an invitation, which may still be to be used. */
  isInvited: boolean
}

export const SessionContext = createContext<Session | null>(null)

/** Whoever is signed in, and what they have changed. */
export function useSession(): Session {
  const session = useContext(SessionContext)
  if (!session) throw new Error('Nobody is signed in here.')
  return session
}

let site: Promise<SiteDetails> | undefined

/** What the site says about itself. undefined is not known yet, and nothing is set if the server couldn't be asked. */
export function useSite(): SiteDetails | undefined {
  const [details, setDetails] = useState<SiteDetails>()
  useEffect(() => {
    let current = true
    site ??= accountApi.site().catch(() => {
      site = undefined
      return {}
    })
    void site.then(found => { if (current) setDetails(found) })
    return () => { current = false }
  }, [])
  return details
}

/** What isn't saved yet, in every group and room. */
export function useSavingStatus() {
  const { saving } = useSession()
  return useSyncExternalStore(saving.watch, () => saving.status)
}

const GroupContext = createContext<Group | null>(null)

export function GroupProvider({ group: { id, name, role }, children }: { group: Membership; children: ReactNode }) {
  const { me: { id: person } } = useSession()
  // Kept for as long as the group is the same, because a new one makes everything load again.
  const api = useMemo(() => kitchenApi(id, person), [id, person])
  const group = useMemo(() => ({ id, name, role, canEdit: canEdit(role), api }), [id, name, role, api])
  return <GroupContext value={group}>{children}</GroupContext>
}

/** The group that is showing, and how to reach what it owns. */
export function useGroup(): Group {
  const group = useContext(GroupContext)
  if (!group) throw new Error('There is no group here.')
  return group
}

/**
 * Loads something when `of` changes. What comes back once it is no longer showing is dropped, errors included. If it
 * failed, it is tried again when the person comes back to the page, such as after signing in again.
 */
export function useLoad<T>(ask: () => Promise<T>, got: (found: T) => void, onError: OnError, of: unknown[]) {
  const { checks } = useSession()
  const loaded = useRef(false)
  useEffect(() => { loaded.current = false }, of)
  useEffect(() => {
    if (loaded.current) return
    let current = true
    ask().then(found => {
      if (!current) return
      loaded.current = true
      got(found)
    }, e => { if (current) onError(e) })
    return () => { current = false }
  }, [...of, checks])
}

export type Listed<T> = {
  /** null until the first part has come. */
  items: T[] | null
  /** Loads the next part. Missing when there is no more, or it is on its way. */
  more?: () => void
  hasMore: boolean
  change: (how: (items: T[]) => T[]) => void
  reload: () => void
}

/** A list that comes in parts. */
export function useList<T extends { id: string }>(ask: (after?: string) => Promise<PageOf<T>>, onError: OnError, of: unknown[]): Listed<T> {
  const [items, setItems] = useState<T[] | null>(null)
  const [next, setNext] = useState<string>()
  const [loading, setLoading] = useState(false)
  const [reloads, setReloads] = useState(0)
  // A part that was asked for before the list started again doesn't belong in it.
  const starts = useRef(0)

  useLoad(() => ask(), page => {
    starts.current++
    setItems(page.items)
    setNext(page.next)
  }, onError, [...of, reloads])

  const more = async () => {
    const start = starts.current
    setLoading(true)
    try {
      const page = await ask(next)
      if (start !== starts.current) return
      setItems(all => [...all!, ...page.items.filter(item => !all!.some(a => a.id === item.id))])
      setNext(page.next)
    } catch (e) {
      onError(e as Error)
    } finally {
      setLoading(false)
    }
  }

  return {
    items, hasMore: next !== undefined, more: next === undefined || loading ? undefined : () => void more(),
    change: how => setItems(all => all && how(all)), reload: () => setReloads(n => n + 1),
  }
}

/** Moves the keyboard to what has this id once the page has changed, for when the button that was pressed goes. */
export function useMoveFocus() {
  const [to, setTo] = useState<{ id: string } | null>(null)
  useEffect(() => { if (to) document.getElementById(to.id)?.focus() }, [to])
  return useCallback((id: string) => setTo({ id }), [])
}
