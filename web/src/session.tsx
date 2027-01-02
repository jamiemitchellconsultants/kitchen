import { createContext, useContext, useEffect, useMemo, useRef, useState, useSyncExternalStore, type ReactNode } from 'react'
import { kitchenApi, type KitchenApi, type Look, type Me, type Membership, type PageOf, type Role } from './api'
import type { Saving } from './saving'

export type Group = Membership & { canEdit: boolean; api: KitchenApi }

/** Tells the person what went wrong. A message replaces the one before it that is `about` the same thing. */
export type OnError = (why: Error | string, about?: string) => void

export const canEdit = (role: Role) => role !== 'view'

/** The group that was open last time, if they are still in it. */
export const groupToShow = (groups: Membership[], remembered: string | null): Membership | null =>
  groups.find(g => g.id === remembered) ?? groups[0] ?? null

/** What someone who opened an invitation can do next. */
export function inviteStep(me: Me | null, look: Look): 'dead' | 'signIn' | 'nameGroup' | 'join' | 'member' {
  if (look.state !== 'open') return 'dead'
  if (!me) return 'signIn'
  if (!look.group) return 'nameGroup'
  return me.groups.some(g => g.id === look.group!.id) ? 'member' : 'join'
}

export const inviteLink = (origin: string, token: string) => `${origin}/invite#${token}`

type Session = {
  me: Me
  saving: Saving
  /** Goes up each time the server says again who is signed in. */
  checks: number
  /** Asks the server again, after something that changes their groups or what they can do. */
  refresh: () => Promise<void>
  signOut: () => void
}

export const SessionContext = createContext<Session | null>(null)

/** Whoever is signed in, and what they have changed. */
export function useSession(): Session {
  const session = useContext(SessionContext)
  if (!session) throw new Error('Nobody is signed in here.')
  return session
}

/** What isn't saved yet, in every group and room. */
export function useSavingStatus() {
  const { saving } = useSession()
  return useSyncExternalStore(saving.watch, () => saving.status)
}

const GroupContext = createContext<Group | null>(null)

export function GroupProvider({ group: { id, name, role }, children }: { group: Membership; children: ReactNode }) {
  // Kept for as long as the group is the same, because a new one makes everything load again.
  const api = useMemo(() => kitchenApi(id), [id])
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
