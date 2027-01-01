import type { Note } from './notes'
import type { DesignOption, Product, ProductDetails, Room, StoredOption, StoredProduct, StoredRoom } from './model'

async function request<T>(method: string, path: string, body?: unknown, keepalive = false): Promise<T> {
  const response = await fetch(`/api/${path}`, {
    method, keepalive,
    headers: body === undefined ? undefined : { 'Content-Type': 'application/json' },
    body: body === undefined ? undefined : JSON.stringify(body),
  })
  if (!response.ok) {
    const problem = await response.json().catch(() => null)
    const fields = Object.entries((problem?.errors ?? {}) as Record<string, string[]>).map(([k, v]) => `${k}: ${v.join(' ')}`)
    throw new Error(fields.join('\n') || problem?.detail || `The server answered with error ${response.status}.`)
  }
  return response.status === 204 ? (undefined as T) : response.json()
}

export const api = {
  rooms: () => request<StoredRoom[]>('GET', 'rooms'),
  addRoom: (room: Room) => request<StoredRoom>('POST', 'rooms', room),
  deleteRoom: (id: string) => request<void>('DELETE', `rooms/${id}`),
  options: (roomId: string) => request<StoredOption[]>('GET', `rooms/${roomId}/options`),
  addOption: (roomId: string, option: DesignOption) => request<StoredOption>('POST', `rooms/${roomId}/options`, option),
  saveOption: (id: string, option: DesignOption, keepalive = false) =>
    request<StoredOption>('PUT', `options/${id}`, option, keepalive),
  copyOption: (id: string, name: string) => request<StoredOption>('POST', `options/${id}/copy`, { name }),
  deleteOption: (id: string) => request<void>('DELETE', `options/${id}`),
  notes: () => request<Note[]>('GET', 'notes'),
  products: () => request<StoredProduct[]>('GET', 'products'),
  readProduct: (from: { url: string } | { text: string }) => request<ProductDetails>('POST', 'products/read', from),
  addProduct: (product: Product) => request<StoredProduct>('POST', 'products', product),
  saveProduct: (id: string, product: Product) => request<StoredProduct>('PUT', `products/${id}`, product),
  deleteProduct: (id: string) => request<void>('DELETE', `products/${id}`),
}
