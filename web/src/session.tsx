import { createContext, useContext, useEffect, useMemo, useRef, useSyncExternalStore, type ReactNode } from 'react'
import { kitchenApi, type KitchenApi, type Me, type Membership, type Role } from './api'
import type { Saving } from './saving'

export type Group = Membership & { canEdit: boolean; api: KitchenApi }

/** Tells the person what went wrong. A message replaces the one before it that is `about` the same thing. */
export type OnError = (why: Error | string, about?: string) => void

export const canEdit = (role: Role) => role !== 'view'

/** The group that was open last time, if they are still in it. */
export const groupToShow = (groups: Membership[], remembered: string | null): Membership | null =>
  groups.find(g => g.id === remembered) ?? groups[0] ?? null

type Session = {
  me: Me
  saving: Saving
  /** Goes up each time the server says again who is signed in. */
  checks: number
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
