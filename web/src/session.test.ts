import { createElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import options from '../../samples/options.json'
import room from '../../samples/room.json'
import { accountApi, adminApi, kitchenApi, ServerError, SignedOutError, SomeoneElseError, watchSession, type KnownPerson, type Look, type Me, type Membership } from './api'
import { EndedNotice } from './EndedNotice'
import { readKitchenFile } from './kitchenFile'
import type { DesignOption } from './model'
import { addressOf, type Note } from './notes'
import { contactLink, failedSignIn, isInvitePage, isPrivacyPage, pageInAddress, roomInAddress, signInAddress, tokenInAddress } from './pages'
import { beforeDeleting, lastHere, megabytes, outcome, people, standing, untilDay } from './people'
import { canEdit, canOpenRoom, groupToShow, inviteLink, inviteNext, inviteStep, mayStillWork, openInvitation, signedInScreen } from './session'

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
    const api = kitchenApi('g1', 'jo')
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
    const first = kitchenApi('g1', 'jo'), second = kitchenApi('g2', 'jo')
    await second.rooms()
    await first.saveOption('o1', options[0] as DesignOption, true)
    expect(asked()).toEqual(['GET /api/groups/g2/rooms', 'PUT /api/groups/g1/options/o1'])
    expect(server.mock.calls[1][1]).toMatchObject({ keepalive: true, body: JSON.stringify(options[0]) })
  })

  it('says when you are signed out', async () => {
    server.mockImplementation(async () => answer(401, { title: 'Unauthorized' }))
    await expect(accountApi.me()).rejects.toThrow(SignedOutError)
    await expect(kitchenApi('g1', 'jo').rooms()).rejects.toThrow(SignedOutError)
  })

  it('tells the page each time it is signed out, from reading a note too', async () => {
    const note: Note = { name: 'plan.md', title: 'Plan', section: 'notes', updatedAt: '', outOfDate: false, size: 1 }
    server.mockImplementation(async () => new Response('# Plan'))
    expect(await kitchenApi('g1', 'jo').readNote(note)).toBe('# Plan')
    const listener = vi.fn()
    const stop = watchSession(listener)
    server.mockImplementation(async () => answer(401))
    await expect(kitchenApi('g1', 'jo').readNote(note)).rejects.toThrow(SignedOutError)
    expect(listener.mock.calls).toEqual([['signedOut']])
    stop()
    await expect(accountApi.me()).rejects.toThrow(SignedOutError)
    expect(listener).toHaveBeenCalledTimes(1)
  })

  it('says who each request is meant for, but when it asks who that is', async () => {
    const person = () => new Headers(server.mock.lastCall![1]?.headers).get('X-Kitchen-Person')
    for (const ask of [
      () => kitchenApi('g1', 'jo').rooms(), () => kitchenApi('g1', 'jo').rename('x'), () => adminApi('jo').people(),
      () => accountApi.look('secret', 'jo'), () => accountApi.accept('secret', 'jo'), () => accountApi.signOut('jo'),
      () => kitchenApi('g1', 'jo').saveOption('o1', options[0] as DesignOption, true),
    ]) {
      await ask()
      expect(person()).toBe('jo')
    }
    await accountApi.me()
    expect(person()).toBeNull()
    await accountApi.look('secret')
    expect(person()).toBeNull()
  })

  it('tells someone else signing in from being signed out', async () => {
    const listener = vi.fn()
    const stop = watchSession(listener)
    server.mockImplementation(async () => answer(401, { detail: 'Someone else is signed in with this browser now.', code: 'someoneElse' }))
    const refused = kitchenApi('g1', 'jo').rooms()
    await expect(refused).rejects.toThrow(SomeoneElseError)
    await expect(refused).rejects.not.toThrow(SignedOutError)
    expect(listener.mock.calls).toEqual([['someoneElse']])
    stop()
  })

  it('says so in words when there is no connection, or something has gone', async () => {
    server.mockImplementation(async () => answer(404, { title: 'Not Found' }))
    await expect(kitchenApi('g1', 'jo').rooms()).rejects.toMatchObject({ status: 404, message: "It isn't there any more, or you can no longer open it." })
    server.mockImplementation(async () => { throw new TypeError('Failed to fetch') })
    await expect(kitchenApi('g1', 'jo').rooms()).rejects.toThrow("The server couldn't be reached.")
  })

  it('passes on why the server refused', async () => {
    server.mockImplementation(async () => answer(403, { detail: 'You can look at this kitchen, but not change it.' }))
    const refused = kitchenApi('g1', 'jo').deleteRoom('r1')
    await expect(refused).rejects.toThrow('You can look at this kitchen, but not change it.')
    await expect(refused).rejects.not.toThrow(SignedOutError)
  })

  it('keeps the token of an invitation out of the address', async () => {
    await accountApi.look('secret')
    await accountApi.accept('secret', 'jo', 'Smith family')
    await accountApi.signOut('jo')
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

  it.each<[Look['state'] | null, string, boolean]>([
    [null, 'signed in', true],
    [null, 'signed out', true],
    ['open', 'signed in', true],
    ['open', 'signed out', true],
    // Only the one who used it can still open their group with it, and by now that has been tried for them.
    ['used', 'signed in', false],
    ['used', 'signed out', true],
    ['expired', 'signed in', false],
    ['expired', 'signed out', false],
    ['cancelled', 'signed out', false],
    ['unknown', 'signed out', false],
  ])('is offered again when it was last seen as %s and they are %s: %s', (state, who, offered) => {
    expect(mayStillWork(state, who === 'signed in')).toBe(offered)
  })

  it('puts the token where servers never see it', () => {
    expect(inviteLink('https://k.example.test', 'abc')).toBe('https://k.example.test/invite#abc')
    expect(new URL(inviteLink('https://k.example.test', 'abc')).pathname).toBe('/invite')
  })

  it('finds the token only on its own page', () => {
    expect(tokenInAddress({ pathname: '/invite', hash: '#abc' })).toBe('abc')
    expect(tokenInAddress({ pathname: '/invite', hash: '' })).toBeNull()
    expect(tokenInAddress({ pathname: '/', hash: '#people' })).toBeNull()
  })

  it('has one page, whatever token is left in the tab', () => {
    expect(isInvitePage('/invite')).toBe(true)
    expect(isInvitePage('/')).toBe(false)
    expect(isInvitePage('/invited')).toBe(false)
  })
})

describe('opening an invitation', () => {
  const group = { id: 'g1', name: 'Smith family' }
  let state: Look['state'], usedBy: string, signedIn: string | null

  beforeEach(() => {
    usedBy = 'sam'
    server.mockImplementation(async address => {
      if (String(address).endsWith('/look')) return answer(200, state === 'open' ? { state, group, role: 'view', invitedBy: 'Jo Smith' } : { state })
      if (!signedIn) return answer(401)
      if (state === 'unknown') return answer(404)
      return state === 'used' && usedBy === signedIn ? answer(200, { group }) : answer(409)
    })
  })

  // Opening the page again finds the token that was kept, and must say the same.
  const openTwice = async () => {
    const first = await openInvitation('secret', signedIn ?? undefined)
    const kept = first.to === 'group' ? null : 'secret'
    return [first, await openInvitation(kept, signedIn ?? undefined)]
  }

  it.each((['open', 'used', 'expired', 'cancelled', 'unknown'] as const).flatMap(s => [[s, null], [s, 'jo']] as const))(
    'shows a link that is %s to %s, and again after a reload', async (is, who) => {
      state = is
      signedIn = who
      const shown = { to: 'show', look: expect.objectContaining({ state: is }) }
      expect(await openTwice()).toEqual([shown, shown])
      // Nothing but a used link is tried without the button.
      expect(asked().filter(a => a.endsWith('/accept'))).toHaveLength(is === 'used' && who ? 2 : 0)
    })

  it('opens the group for whoever used the link, and then has no link', async () => {
    state = 'used'
    usedBy = signedIn = 'jo'
    expect(await openTwice()).toEqual([{ to: 'group', groupId: 'g1' }, { to: 'noLink' }])
  })

  it('says what went wrong when the server is away', async () => {
    server.mockImplementation(async () => { throw new TypeError('Failed to fetch') })
    expect(await openInvitation('secret')).toEqual({ to: 'say', problem: "The server couldn't be reached. Check your connection." })
  })

  const open: Look = { state: 'open', group }
  it.each<[string, Look, boolean, Parameters<typeof inviteNext>[2], ReturnType<typeof inviteNext>]>([
    ['the button works', open, true, { group }, { to: 'group', groupId: 'g1' }],
    ['it stopped working since it was opened', open, true, new ServerError(409, 'x'), { to: 'lookAgain' }],
    ['it is gone since it was opened', open, true, new ServerError(404, 'x'), { to: 'lookAgain' }],
    ['the account is gone', open, true, new SignedOutError(), { to: 'signIn' }],
    ['Keycloak is away', open, true, new ServerError(502, 'Try again in a moment.'), { to: 'say', problem: 'Try again in a moment.' }],
    ['the name is no good', open, true, new ServerError(400, 'One line.'), { to: 'say', problem: 'One line.' }],
    ['it is used, before trying it', { state: 'used' }, true, undefined, { to: 'accept' }],
    ['it is used, and signed out', { state: 'used' }, false, undefined, { to: 'show', look: { state: 'used' } }],
    ['someone else used it', { state: 'used' }, true, new ServerError(409, 'x'), { to: 'show', look: { state: 'used' } }],
    ['it is used, and the account is gone', { state: 'used' }, true, new SignedOutError(), { to: 'signIn' }],
    ['it is used, and Keycloak is away', { state: 'used' }, true, new ServerError(502, 'Later.'), { to: 'say', problem: 'Later.' }],
  ])('knows what comes next when %s', (_, look, isSignedIn, accepted, next) => {
    expect(inviteNext(look, isSignedIn, accepted)).toEqual(next)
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
    const api = kitchenApi('g1', 'jo')
    await api.members()
    await api.members('next')
    await api.invitations('next')
    await adminApi('jo').people()
    await adminApi('jo').groups('next')
    expect(asked()).toEqual([
      'GET /api/groups/g1/members', 'GET /api/groups/g1/members?after=next', 'GET /api/groups/g1/invitations?after=next',
      'GET /api/admin/people', 'GET /api/admin/groups?after=next',
    ])
  })

  it('changes the group itself at its own address', async () => {
    await kitchenApi('g1', 'jo').rename('The Smiths')
    await kitchenApi('g1', 'jo').deleteGroup()
    await adminApi('jo').handOn('g1', 'sam')
    expect(asked()).toEqual(['PUT /api/groups/g1', 'DELETE /api/groups/g1', 'PUT /api/admin/groups/g1/owner'])
    expect(server.mock.calls[2][1]?.body).toBe('{"person":"sam"}')
  })

  it('deletes someone, and asks first', async () => {
    server.mockImplementation(async () => answer(204))
    await adminApi('jo').deletePerson('al')
    expect(asked()).toEqual(['DELETE /api/admin/people/al'])
    expect(beforeDeleting('Jo Smith')).toBe("Delete Jo Smith's login, name and address? What they made stays with their group. You can't undo this.")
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

  it('says what came of deactivating and reactivating, going by the row that came back', () => {
    const al: KnownPerson = { id: 'al', name: 'Al', email: '', groups: 1, lastSeenAt: '', deactivated: false, keycloakPending: false }
    const shut = { ...al, deactivated: true }, pending = { ...shut, keycloakPending: true }
    const warning = "Al: Shut out of Kitchen. Their sign-in account couldn't be reached: press Deactivate again."
    expect([shut, pending, al].map(p => outcome(p, 'deactivate'))).toEqual(['Al is deactivated.', warning, 'Al is active.'])
    expect([al, shut, pending].map(p => outcome(p, 'reactivate'))).toEqual(['Al can sign in again.', 'Al is still deactivated.', warning])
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

describe('what someone signed in sees first', () => {
  const groups: Membership[] = [{ id: 'g1', name: 'Smith family', role: 'owner' }]

  it.each<[string, boolean, Membership[], ReturnType<typeof signedInScreen>]>([
    ['an admin in no group', true, [], 'admin'],
    ['someone in no group', false, [], 'noGroup'],
    ['an admin with a group', true, groups, 'group'],
    ['someone with a group', false, groups, 'group'],
  ])('is right for %s', (_, admin, theirs, screen) => { expect(signedInScreen({ admin, groups: theirs })).toBe(screen) })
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

it('finds the privacy page', () => {
  expect(['/privacy', '/privacy/', '/Privacy', '/', '/invite', '/privacy/more', '/privacy-policy'].map(isPrivacyPage)).toEqual([true, true, true, false, false, false, false])
})

it('links to an email or web address to write to, and to nothing else', () => {
  expect(['help@example.test', 'https://example.test/help', 'Jo, next door', 'javascript:alert(1)', 'jo@example.test?bcc=al@example.test'].map(contactLink))
    .toEqual(['mailto:help@example.test', 'https://example.test/help', null, null, null])
})

describe('a room in the address', () => {
  const [g, r] = ['0198a1b2-0000-7000-8000-00000000000a', '0198a1b2-0000-7000-8000-00000000000b']
  const jo = (...groups: string[]): Me =>
    ({ id: 'jo', name: 'Jo', email: '', admin: false, groups: groups.map(id => ({ id, name: id, role: 'view' })) })

  it('is found, however its ids are written', () => {
    expect(roomInAddress(`#room/${g}/${r}`)).toEqual({ groupId: g, roomId: r })
    expect(roomInAddress(`#room/${g.toUpperCase()}/${r.toUpperCase()}`)).toEqual({ groupId: g, roomId: r })
  })

  it.each(['', '#', '#room', '#rooms', `#rooms/${g}/${r}`, `#notes/${g}/${r}`])('is not asked for in %s', hash => {
    expect([roomInAddress(hash), signInAddress(hash)]).toEqual([null, '/sign-in'])
  })

  it.each(['#room/', '#room/x', `#room/${g}`, `#room/${g}/`, `#room/${g}/${r}/more`, `#room/../${r}`, '#ROOM/%00'])('is asked for in %s, and is no room', async hash => {
    const room = roomInAddress(hash)!
    expect(room).toEqual({ groupId: '', roomId: '' })
    expect(await canOpenRoom(jo(g), room)).toBe(false)
    expect(server).not.toHaveBeenCalled()
    // What can't be read isn't sent along, only that a room was asked for.
    expect(signInAddress(hash)).toBe('/sign-in?returnUrl=%2F%23room%2F')
  })

  it('belongs to the planner, and is still asked for after signing in', () => {
    expect(pageInAddress(`#room/${g}/${r}`)).toEqual({ page: 'planner' })
    expect(signInAddress(`#room/${g}/${r}`)).toBe(`/sign-in?returnUrl=%2F%23room%2F${g}%2F${r}`)
  })

  it.each([[`#room/${g}/${r}`, `/sign-in?returnUrl=%2F%23room%2F${g}%2F${r}`], ['', '/sign-in']])(
    'goes along to the tab that someone signs in again on, for %j', (hash, address) => {
      expect(renderToStaticMarkup(createElement(EndedNotice, { hash }))).toContain(`href="${address}"`)
    })

  it('opens only if it is there, in a group of theirs', async () => {
    server.mockImplementation(async () => answer(200, [{ id: r, updatedAt: '', room }]))
    expect(await canOpenRoom(jo('g1', g), { groupId: g, roomId: r })).toBe(true)
    expect(asked()).toEqual([`GET /api/groups/${g}/rooms`])
    expect(await canOpenRoom(jo(g), { groupId: g, roomId: g })).toBe(false)
    // Nothing is asked about someone else's group.
    server.mockClear()
    expect(await canOpenRoom(jo('g1'), { groupId: g, roomId: r })).toBe(false)
    expect(await canOpenRoom(jo(), { groupId: g, roomId: r })).toBe(false)
    expect(server).not.toHaveBeenCalled()
  })

  it('is not there either if they have just been removed, but may be if the server is away', async () => {
    server.mockImplementation(async () => answer(404))
    expect(await canOpenRoom(jo(g), { groupId: g, roomId: r })).toBe(false)
    for (const status of [401, 500]) {
      server.mockImplementation(async () => answer(status))
      await expect(canOpenRoom(jo(g), { groupId: g, roomId: r })).rejects.toThrow()
    }
  })
})

it('asks what the site says about itself for nobody in particular', async () => {
  server.mockImplementation(async () => answer(200, { operator: 'Jo Smith' }))
  expect(await accountApi.site()).toEqual({ operator: 'Jo Smith' })
  expect(asked()).toEqual(['GET /api/site'])
  expect(server.mock.calls[0][1]?.headers).not.toHaveProperty('X-Kitchen-Person')
})
