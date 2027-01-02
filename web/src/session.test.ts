import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import options from '../../samples/options.json'
import room from '../../samples/room.json'
import { accountApi, adminApi, kitchenApi, SignedOutError, watchSignedOut, type KnownPerson, type Look, type Me, type Membership } from './api'
import { readKitchenFile } from './kitchenFile'
import type { DesignOption } from './model'
import { addressOf, type Note } from './notes'
import { failedSignIn, pageInAddress, tokenInAddress } from './pages'
import { lastHere, megabytes, people, standing, untilDay } from './people'
import { canEdit, groupToShow, inviteLink, inviteStep } from './session'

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

describe('an invitation', () => {
  const me = (...groups: string[]): Me => ({
    id: 'jo', name: 'Jo Smith', email: 'jo@example.test', admin: false, groups: groups.map(id => ({ id, name: id, role: 'view' })),
  })
  const join: Look = { state: 'open', group: { id: 'g1', name: 'Smith family' }, role: 'view', invitedBy: 'Jo Smith' }
  const start: Look = { state: 'open', invitedBy: 'Jo Smith' }

  it.each<[string, Me | null, Look, ReturnType<typeof inviteStep>]>([
    ['used', me(), { state: 'used' }, 'dead'],
    ['used, and signed out', null, { state: 'used' }, 'dead'],
    ['expired', me(), { state: 'expired' }, 'dead'],
    ['cancelled', me(), { state: 'cancelled' }, 'dead'],
    ['unknown', null, { state: 'unknown' }, 'dead'],
    ['open, and signed out', null, join, 'signIn'],
    ['open to start a group, and signed out', null, start, 'signIn'],
    ['open to start a group', me('g2'), start, 'nameGroup'],
    ['open', me('g2'), join, 'join'],
    ['open, to a group they are in', me('g2', 'g1'), join, 'member'],
  ])('shows the right step when it is %s', (_, who, look, step) => { expect(inviteStep(who, look)).toBe(step) })

  it('puts the token where servers never see it', () => {
    expect(inviteLink('https://k.example.test', 'abc')).toBe('https://k.example.test/invite#abc')
    expect(new URL(inviteLink('https://k.example.test', 'abc')).pathname).toBe('/invite')
  })

  it('finds the token only on its own page', () => {
    expect(tokenInAddress({ pathname: '/invite', hash: '#abc' })).toBe('abc')
    expect(tokenInAddress({ pathname: '/invite', hash: '' })).toBeNull()
    expect(tokenInAddress({ pathname: '/', hash: '#people' })).toBeNull()
  })
})

describe('a sign-in that failed', () => {
  it('is known by its marker, which is then taken out of the address', () => {
    expect(failedSignIn('https://k.example.test/?signIn=failed')).toBe('/')
    expect(failedSignIn('https://k.example.test/invite?from=post&signIn=failed')).toBe('/invite?from=post')
    expect(failedSignIn('https://k.example.test/?signIn=failed&signIn=failed#notes')).toBe('/#notes')
  })

  it.each(['/', '/invite?from=post', '/?signIn=<b>Call+us</b>', '/?signIn=', '/#signIn=failed'])('is not seen in %s', address => {
    expect(failedSignIn(`https://k.example.test${address}`)).toBeNull()
  })
})

describe('people and admin', () => {
  it('asks for more from where the last part of a list ended', async () => {
    const api = kitchenApi('g1')
    await api.members()
    await api.members('next')
    await api.invitations('next')
    await adminApi.people()
    await adminApi.groups('next')
    expect(asked()).toEqual([
      'GET /api/groups/g1/members', 'GET /api/groups/g1/members?after=next', 'GET /api/groups/g1/invitations?after=next',
      'GET /api/admin/people', 'GET /api/admin/groups?after=next',
    ])
  })

  it('changes the group itself at its own address', async () => {
    await kitchenApi('g1').rename('The Smiths')
    await kitchenApi('g1').deleteGroup()
    await adminApi.handOn('g1', 'sam')
    expect(asked()).toEqual(['PUT /api/groups/g1', 'DELETE /api/groups/g1', 'PUT /api/admin/groups/g1/owner'])
    expect(server.mock.calls[2][1]?.body).toBe('{"person":"sam"}')
  })

  it('says when someone was last here', () => {
    const now = new Date(2027, 0, 2, 9)
    const on = (...[y, m, d, h]: [number, number, number, number]) => lastHere(new Date(y, m, d, h).toISOString(), now)
    expect(on(2027, 0, 2, 0)).toBe('today')
    expect(on(2027, 0, 1, 23)).toBe('yesterday')
    expect(on(2026, 11, 3, 12)).toBe('3 December')
    expect(on(2025, 11, 3, 12)).toBe('3 December 2025')
  })

  it('says how long a link works, how big a group is, and how many people', () => {
    expect(untilDay(new Date(2027, 0, 9, 9).toISOString())).toBe('9 January')
    expect([0, 1, 52_429, 1_572_864, 18 * 1024 * 1024].map(megabytes)).toEqual(['0 MB', 'under 0.1 MB', '0.1 MB', '1.5 MB', '18 MB'])
    expect([1, 3].map(people)).toEqual(['1 person', '3 people'])
  })

  it('says how things stand with someone', () => {
    const al: KnownPerson = { id: 'al', name: 'Al', email: '', groups: 1, lastSeenAt: '', deactivated: false, keycloakPending: false }
    expect(standing(al)).toBeNull()
    expect(standing({ ...al, deactivated: true })).toBe('Deactivated')
    expect(standing({ ...al, deactivated: true, keycloakPending: true }))
      .toBe("Shut out of Kitchen. Their sign-in account couldn't be reached: press Deactivate again.")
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
