import { addressOf, type Note } from './notes'
import type { DesignOption, Product, ProductDetails, Room, StoredOption, StoredProduct, StoredRoom } from './model'

export type Role = 'view' | 'edit' | 'owner'
export type Membership = { id: string; name: string; role: Role }
export type Me = { id: string; name: string; email: string; admin: boolean; groups: Membership[] }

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

/** The server refused, or had a fault. `status` is the HTTP status it answered with. */
export class ServerError extends Error {
  status: number
  constructor(status: number, message: string) {
    super(message)
    this.status = status
  }
}

const signedOutListeners = new Set<() => void>()

/** Calls back whenever the server answers that nobody is signed in, whatever it was asked for. */
export function watchSignedOut(listener: () => void) {
  signedOutListeners.add(listener)
  return () => { signedOutListeners.delete(listener) }
}

async function send(method: string, address: string, body?: unknown, keepalive = false): Promise<Response> {
  const response = await fetch(address, {
    method, keepalive,
    headers: body === undefined ? undefined : { 'Content-Type': 'application/json' },
    body: body === undefined ? undefined : JSON.stringify(body),
  }).catch(() => { throw new Error("The server couldn't be reached. Check your connection.") })
  if (response.status === 401) {
    for (const listener of signedOutListeners) listener()
    throw new SignedOutError()
  }
  if (!response.ok) {
    const problem = await response.json().catch(() => null)
    const fields = Object.entries((problem?.errors ?? {}) as Record<string, string[]>).map(([k, v]) => `${k}: ${v.join(' ')}`)
    throw new ServerError(response.status, fields.join('\n') || problem?.detail || (response.status === 404
      ? "It isn't there any more, or you can no longer open it." : `The server answered with error ${response.status}.`))
  }
  return response
}

async function request<T>(method: string, address: string, body?: unknown, keepalive?: boolean): Promise<T> {
  const response = await send(method, address, body, keepalive)
  return response.status === 204 ? (undefined as T) : response.json()
}

const from = (after?: string) => (after === undefined ? '' : `?after=${encodeURIComponent(after)}`)

export const accountApi = {
  me: () => request<Me>('GET', '/api/me'),
  look: (token: string) => request<Look>('POST', '/api/invitations/look', { token }),
  /** `groupName` is for a link that starts a group. */
  accept: (token: string, groupName?: string) =>
    request<{ group: { id: string; name: string } }>('POST', '/api/invitations/accept', { token, groupName }),
  /** Answers where to go next, to sign out of Keycloak too. */
  signOut: () => request<{ url: string }>('POST', '/sign-out'),
}

const person = (id: string) => `/api/admin/people/${id}`

/** What only an admin can ask for. */
export const adminApi = {
  people: (after?: string) => request<PageOf<KnownPerson>>('GET', `/api/admin/people${from(after)}`),
  deactivate: (id: string) => request<KnownPerson>('POST', `${person(id)}/deactivate`),
  reactivate: (id: string) => request<KnownPerson>('POST', `${person(id)}/reactivate`),
  newPassword: (id: string) => request<{ password: string }>('POST', `${person(id)}/new-password`),
  groups: (after?: string) => request<PageOf<KnownGroup>>('GET', `/api/admin/groups${from(after)}`),
  handOn: (groupId: string, to: string) => request<void>('PUT', `/api/admin/groups/${groupId}/owner`, { person: to }),
  invitations: (after?: string) => request<PageOf<Invitation>>('GET', `/api/admin/invitations${from(after)}`),
  invite: (label: string) => request<NewInvitation>('POST', '/api/admin/invitations', { label }),
  cancelInvitation: (id: string) => request<void>('DELETE', `/api/admin/invitations/${id}`),
}

export type KitchenApi = ReturnType<typeof kitchenApi>

/** Everything one group owns. What it sends goes to that group, even if another is showing by then. */
export function kitchenApi(groupId: string) {
  const ask = <T>(method: string, path: string, body?: unknown, keepalive?: boolean) =>
    request<T>(method, `/api/groups/${groupId}/${path}`, body, keepalive)
  return {
    rename: (name: string) => request<Membership>('PUT', `/api/groups/${groupId}`, { name }),
    deleteGroup: () => request<void>('DELETE', `/api/groups/${groupId}`),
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
    readNote: async (note: Note) => (await send('GET', addressOf(groupId, note))).text(),
    products: () => ask<StoredProduct[]>('GET', 'products'),
    readProduct: (from: { url: string } | { text: string }) => ask<ProductDetails>('POST', 'products/read', from),
    addProduct: (product: Product) => ask<StoredProduct>('POST', 'products', product),
    saveProduct: (id: string, product: Product) => ask<StoredProduct>('PUT', `products/${id}`, product),
    deleteProduct: (id: string) => ask<void>('DELETE', `products/${id}`),
  }
}
