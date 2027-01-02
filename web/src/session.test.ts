import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import options from '../../samples/options.json'
import room from '../../samples/room.json'
import { accountApi, kitchenApi, SignedOutError, watchSignedOut, type Membership } from './api'
import { readKitchenFile } from './kitchenFile'
import type { DesignOption } from './model'
import { addressOf, type Note } from './notes'
import { pageInAddress } from './pages'
import { canEdit, groupToShow } from './session'

const server = vi.fn<typeof fetch>()
const asked = () => server.mock.calls.map(([address, how]) => `${how?.method} ${address}`)
const answer = (status: number, body?: unknown) => new Response(body === undefined ? null : JSON.stringify(body), { status })

beforeEach(() => {
  server.mockReset().mockImplementation(async () => answer(200, []))
  vi.stubGlobal('fetch', server)
})
afterEach(() => { vi.unstubAllGlobals() })

describe('asking the server', () => {
  it('asks within its own group', async () => {
    const api = kitchenApi('g1')
    await api.rooms()
    await api.copyOption('o1', 'Copy')
    await api.products()
    await api.notes()
    expect(asked()).toEqual([
      'GET /api/groups/g1/rooms', 'POST /api/groups/g1/options/o1/copy', 'GET /api/groups/g1/products', 'GET /api/groups/g1/notes',
    ])
    expect(addressOf('g1', { name: 'hob.jpg', title: 'Hob', section: 'photos', updatedAt: '', outOfDate: false, size: 1 }))
      .toBe('/api/groups/g1/notes/hob.jpg')
  })

  it('keeps a waiting save in the group it was made in', async () => {
    const first = kitchenApi('g1'), second = kitchenApi('g2')
    await second.rooms()
    await first.saveOption('o1', options[0] as DesignOption, true)
    expect(asked()).toEqual(['GET /api/groups/g2/rooms', 'PUT /api/groups/g1/options/o1'])
    expect(server.mock.calls[1][1]).toMatchObject({ keepalive: true, body: JSON.stringify(options[0]) })
  })

  it('says when you are signed out', async () => {
    server.mockImplementation(async () => answer(401, { title: 'Unauthorized' }))
    await expect(accountApi.me()).rejects.toThrow(SignedOutError)
    await expect(kitchenApi('g1').rooms()).rejects.toThrow(SignedOutError)
  })

  it('tells the page each time it is signed out, from reading a note too', async () => {
    const note: Note = { name: 'plan.md', title: 'Plan', section: 'notes', updatedAt: '', outOfDate: false, size: 1 }
    server.mockImplementation(async () => new Response('# Plan'))
    expect(await kitchenApi('g1').readNote(note)).toBe('# Plan')
    const listener = vi.fn()
    const stop = watchSignedOut(listener)
    server.mockImplementation(async () => answer(401))
    await expect(kitchenApi('g1').readNote(note)).rejects.toThrow(SignedOutError)
    expect(listener).toHaveBeenCalledTimes(1)
    stop()
    await expect(accountApi.me()).rejects.toThrow(SignedOutError)
    expect(listener).toHaveBeenCalledTimes(1)
  })

  it('says so in words when there is no connection, or something has gone', async () => {
    server.mockImplementation(async () => answer(404, { title: 'Not Found' }))
    await expect(kitchenApi('g1').rooms()).rejects.toMatchObject({ status: 404, message: "It isn't there any more, or you can no longer open it." })
    server.mockImplementation(async () => { throw new TypeError('Failed to fetch') })
    await expect(kitchenApi('g1').rooms()).rejects.toThrow("The server couldn't be reached.")
  })

  it('passes on why the server refused', async () => {
    server.mockImplementation(async () => answer(403, { detail: 'You can look at this kitchen, but not change it.' }))
    const refused = kitchenApi('g1').deleteRoom('r1')
    await expect(refused).rejects.toThrow('You can look at this kitchen, but not change it.')
    await expect(refused).rejects.not.toThrow(SignedOutError)
  })

  it('keeps the token of an invitation out of the address', async () => {
    await accountApi.look('secret')
    await accountApi.accept('secret', 'Smith family')
    await accountApi.signOut()
    expect(asked()).toEqual(['POST /api/invitations/look', 'POST /api/invitations/accept', 'POST /sign-out'])
    expect(server.mock.calls.map(([, how]) => how?.body)).toEqual(['{"token":"secret"}', '{"token":"secret","groupName":"Smith family"}', undefined])
  })
})

describe('your groups', () => {
  const groups: Membership[] = [{ id: 'g1', name: 'Smith family', role: 'owner' }, { id: 'g2', name: 'The Joneses', role: 'view' }]

  it('opens the one you had open, if you are still in it', () => {
    expect(groupToShow(groups, 'g2')?.name).toBe('The Joneses')
    expect(groupToShow(groups, 'left')?.name).toBe('Smith family')
    expect(groupToShow(groups, null)?.name).toBe('Smith family')
    expect(groupToShow([], 'g1')).toBeNull()
  })

  it('lets everyone but viewers change things', () => {
    expect((['view', 'edit', 'owner'] as const).map(canEdit)).toEqual([false, true, true])
  })
})

describe('importing', () => {
  it('reads a whole kitchen file', () => {
    expect(readKitchenFile(JSON.stringify({ room, options }))).toEqual({ room, options })
  })

  it('reads a room shared from the phone', () => {
    expect(readKitchenFile(JSON.stringify(room))).toEqual({ room, options: [] })
  })

  it.each(['{}', 'x', '', 'null', '[]', '{"room":{},"options":[]}', JSON.stringify({ room }), JSON.stringify(options)])('refuses anything else: %.20s', text => {
    expect(() => readKitchenFile(text)).toThrow("That isn't a kitchen file.")
  })
})

it('finds each page in the address', () => {
  expect(['', '#', '#notes', '#notes/', '#notes/hob.jpg', '#people', '#admin', '#nowhere'].map(pageInAddress)).toEqual([
    { page: 'planner' }, { page: 'planner' }, { page: 'notes', note: null }, { page: 'notes', note: null }, { page: 'notes', note: 'hob.jpg' },
    { page: 'people' }, { page: 'admin' }, { page: 'planner' },
  ])
})
