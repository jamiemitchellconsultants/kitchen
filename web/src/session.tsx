import { createContext, useContext, useMemo, type ReactNode } from 'react'
import { kitchenApi, type KitchenApi, type Membership, type Role } from './api'

export type Group = Membership & { canEdit: boolean; api: KitchenApi }

export const canEdit = (role: Role) => role !== 'view'

/** The group that was open last time, if they are still in it. */
export const groupToShow = (groups: Membership[], remembered: string | null): Membership | null =>
  groups.find(g => g.id === remembered) ?? groups[0] ?? null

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
