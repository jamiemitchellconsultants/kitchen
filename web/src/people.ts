import type { KnownPerson, Role } from './api'

export const roleNames: Record<Role, string> = { view: 'Can view', edit: 'Can edit', owner: 'Owner' }

const startOfDay = (d: Date) => new Date(d.getFullYear(), d.getMonth(), d.getDate()).getTime()
const DAY = 24 * 60 * 60 * 1000

export function lastHere(date: string, now = new Date()): string {
  const then = new Date(date)
  // Rounded, because a day is an hour longer or shorter when the clocks change.
  const days = Math.round((startOfDay(now) - startOfDay(then)) / DAY)
  if (days <= 0) return 'today'
  if (days === 1) return 'yesterday'
  return then.toLocaleDateString('en-GB', { day: 'numeric', month: 'long', year: days > 330 ? 'numeric' : undefined })
}

export const untilDay = (date: string) => new Date(date).toLocaleDateString('en-GB', { day: 'numeric', month: 'long' })

export function megabytes(bytes: number): string {
  const size = bytes / 1024 / 1024
  if (size > 0 && size < 0.05) return 'under 0.1 MB'
  return `${Number(size.toFixed(size < 10 ? 1 : 0))} MB`
}

const counted = (one: string, many: string) => (n: number) => `${n} ${n === 1 ? one : many}`
export const people = counted('person', 'people')
export const groups = counted('group', 'groups')

/** What an admin needs to know about someone, if anything. */
export function standing({ deactivated, keycloakPending }: KnownPerson): string | null {
  if (!deactivated) return null
  return keycloakPending ? "Shut out of Kitchen. Their sign-in account couldn't be reached: press Deactivate again." : 'Deactivated'
}
