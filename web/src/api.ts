import { addressOf, type Note } from './notes'
import type { DesignOption, Product, ProductDetails, Room, StoredOption, StoredProduct, StoredRoom } from './model'

export type Role = 'view' | 'edit' | 'owner'
export type Membership = { id: string; name: string; role: Role }
export type Me = { id: string; name: string; email: string; admin: boolean; groups: Membership[] }

/** What the site says about itself. Each part is there only if whoever runs it has set it. */
export type SiteDetails = { operator?: string; contact?: string; backups?: string; scannerLink?: string }

/** What a link can be used for. Everything but `state` is there only while it is open, and `group` only if it joins one. */
export type Look = {
  state: 'open' | 'used' | 'expired' | 'cancelled' | 'unknown'
  group?: { id: string; name: string }
  role?: Role
  invitedBy?: string
}

/** Part of a list. Send `next` back as `after` for the rest. There is none on the last page. */
export type PageOf<T> = { items: T[]; next?: string }

export type Member = { id: string; name: string; email: string; role: Role }

/** A link that waits to be used. Without a role, it starts a group. */
export type Invitation = { id: string; label: string; role?: Role; expiresAt: string }

/** A link just made. Its token is never sent again. */
export type NewInvitation = Invitation & { token: string }

/** Someone as an admin sees them. `keycloakPending` is when they are deactivated, but can still sign in to Keycloak. */
export type KnownPerson = {
  id: string; name: string; email: string; groups: number; lastSeenAt: string; deactivated: boolean; keycloakPending: boolean
}

/** A group as an admin sees it. `editors` could be handed it, and are there only while its owner is deactivated. */
export type KnownGroup = {
  id: string; name: string; owner?: string; ownerDeactivated: boolean; people: number; bytes: number
  editors?: { id: string; name: string }[]
}

export class SignedOutError extends Error {
  constructor() { super("You've been signed out.") }
}

/** Someone else has signed in with this browser since the page was opened, so the server did nothing. */
export class SomeoneElseError extends Error {
  constructor() { super('Someone else is signed in with this browser now.') }
}

/** The server refused, or had a fault. `status` is the HTTP status it answered with. */
export class ServerError extends Error {
  status: number
  constructor(status: number, message: string) {
    super(message)
    this.status = status
  }
}

type SessionChange = 'signedOut' | 'someoneElse'
const sessionListeners = new Set<(change: SessionChange) => void>()

/** Calls back whenever the server answers that whoever asked isn't signed in now, whatever they asked for. */
export function watchSession(listener: (change: SessionChange) => void) {
  sessionListeners.add(listener)
  return () => { sessionListeners.delete(listener) }
}

/**
 * `person` is who the request is for. Only the server knows who this browser is signed in as when it arrives, and it
 * refuses what is meant for someone else. null is for asking who that is, and for when nobody is signed in.
 */
async function send(person: string | null, method: string, address: string, body?: unknown, keepalive = false): Promise<Response> {
  const response = await fetch(address, {
    method, keepalive,
    headers: {
      ...(person !== null && { 'X-Kitchen-Person': person }),
      ...(body !== undefined && { 'Content-Type': 'application/json' }),
    },
    body: body === undefined ? undefined : JSON.stringify(body),
  }).catch(() => { throw new Error("The server couldn't be reached. Check your connection.") })
  if (response.status === 401) {
    const isSomeoneElse = (await response.json().catch(() => null))?.code === 'someoneElse'
    for (const listener of sessionListeners) listener(isSomeoneElse ? 'someoneElse' : 'signedOut')
    throw isSomeoneElse ? new SomeoneElseError() : new SignedOutError()
  }
  if (!response.ok) {
    const problem = await response.json().catch(() => null)
    const fields = Object.entries((problem?.errors ?? {}) as Record<string, string[]>).map(([k, v]) => `${k}: ${v.join(' ')}`)
    throw new ServerError(response.status, fields.join('\n') || problem?.detail || (response.status === 404
      ? "It isn't there any more, or you can no longer open it." : `The server answered with error ${response.status}.`))
  }
  return response
}

async function request<T>(person: string | null, method: string, address: string, body?: unknown, keepalive?: boolean): Promise<T> {
  const response = await send(person, method, address, body, keepalive)
  return response.status === 204 ? (undefined as T) : response.json()
}

const from = (after?: string) => (after === undefined ? '' : `?after=${encodeURIComponent(after)}`)

export const accountApi = {
  me: () => request<Me>(null, 'GET', '/api/me'),
  site: () => request<SiteDetails>(null, 'GET', '/api/site'),
  look: (token: string, person?: string) => request<Look>(person ?? null, 'POST', '/api/invitations/look', { token }),
  /** `groupName` is for a link that starts a group. */
  accept: (token: string, person: string, groupName?: string) =>
    request<{ group: { id: string; name: string } }>(person, 'POST', '/api/invitations/accept', { token, groupName }),
  /** Answers where to go next, to sign out of Keycloak too. */
  signOut: (person: string) => request<{ url: string }>(person, 'POST', '/sign-out'),
}

/** What only an admin can ask for. */
export function adminApi(admin: string) {
  const ask = <T>(method: string, path: string, body?: unknown) => request<T>(admin, method, `/api/admin/${path}`, body)
  return {
    people: (after?: string) => ask<PageOf<KnownPerson>>('GET', `people${from(after)}`),
    deactivate: (id: string) => ask<KnownPerson>('POST', `people/${id}/deactivate`),
    reactivate: (id: string) => ask<KnownPerson>('POST', `people/${id}/reactivate`),
    /** Only for someone deactivated who owns no group. */
    deletePerson: (id: string) => ask<void>('DELETE', `people/${id}`),
    newPassword: (id: string) => ask<{ password: string }>('POST', `people/${id}/new-password`),
    groups: (after?: string) => ask<PageOf<KnownGroup>>('GET', `groups${from(after)}`),
    handOn: (groupId: string, to: string) => ask<void>('PUT', `groups/${groupId}/owner`, { person: to }),
    invitations: (after?: string) => ask<PageOf<Invitation>>('GET', `invitations${from(after)}`),
    invite: (label: string) => ask<NewInvitation>('POST', 'invitations', { label }),
    cancelInvitation: (id: string) => ask<void>('DELETE', `invitations/${id}`),
  }
}

export type KitchenApi = ReturnType<typeof kitchenApi>

/** Everything one group owns, for one person. What it sends stays theirs, and goes to that group, whatever is showing by then. */
export function kitchenApi(groupId: string, person: string) {
  const ask = <T>(method: string, path: string, body?: unknown, keepalive?: boolean) =>
    request<T>(person, method, `/api/groups/${groupId}/${path}`, body, keepalive)
  return {
    groupId, person,
    rename: (name: string) => request<Membership>(person, 'PUT', `/api/groups/${groupId}`, { name }),
    deleteGroup: () => request<void>(person, 'DELETE', `/api/groups/${groupId}`),
    members: (after?: string) => ask<PageOf<Member>>('GET', `members${from(after)}`),
    /** Making someone the owner hands the group over. */
    changeRole: (id: string, role: Role) => ask<void>('PUT', `members/${id}`, { role }),
    removeMember: (id: string) => ask<void>('DELETE', `members/${id}`),
    invitations: (after?: string) => ask<PageOf<Invitation>>('GET', `invitations${from(after)}`),
    invite: (label: string, role: Role) => ask<NewInvitation>('POST', 'invitations', { label, role }),
    cancelInvitation: (id: string) => ask<void>('DELETE', `invitations/${id}`),
    rooms: () => ask<StoredRoom[]>('GET', 'rooms'),
    addRoom: (room: Room) => ask<StoredRoom>('POST', 'rooms', room),
    deleteRoom: (id: string) => ask<void>('DELETE', `rooms/${id}`),
    options: (roomId: string) => ask<StoredOption[]>('GET', `rooms/${roomId}/options`),
    addOption: (roomId: string, option: DesignOption) => ask<StoredOption>('POST', `rooms/${roomId}/options`, option),
    saveOption: (id: string, option: DesignOption, keepalive = false) =>
      ask<StoredOption>('PUT', `options/${id}`, option, keepalive),
    copyOption: (id: string, name: string) => ask<StoredOption>('POST', `options/${id}/copy`, { name }),
    deleteOption: (id: string) => ask<void>('DELETE', `options/${id}`),
    notes: () => ask<Note[]>('GET', 'notes'),
    readNote: async (note: Note) => (await send(person, 'GET', addressOf(groupId, note))).text(),
    products: () => ask<StoredProduct[]>('GET', 'products'),
    readProduct: (from: { url: string } | { text: string }) => ask<ProductDetails>('POST', 'products/read', from),
    addProduct: (product: Product) => ask<StoredProduct>('POST', 'products', product),
    saveProduct: (id: string, product: Product) => ask<StoredProduct>('PUT', `products/${id}`, product),
    deleteProduct: (id: string) => ask<void>('DELETE', `products/${id}`),
  }
}
