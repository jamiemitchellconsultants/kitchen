import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { accountApi, kitchenApi, type Me } from './api'
import type { DesignOption, StoredOption } from './model'
import { Saving, savingWords, whoIsHereNow, type SavingEvent } from './saving'

const design = (notes: string, size = 0): DesignOption => ({ name: 'Galley', notes: notes + 'x'.repeat(size), placements: [] })
const answer = (status: number, body?: unknown) => new Response(body === undefined ? null : JSON.stringify(body), { status })

const jo: Me = { id: 'jo', name: 'Jo Smith', email: 'jo@example.test', admin: false, groups: [] }
const sam: Me = { ...jo, id: 'sam', name: 'Sam Smith' }

/** Who the browser is signed in as. null is nobody. */
let signedIn: Me | null
/** What the server has, and how it answers a save in place of keeping it. */
let kept: Record<string, DesignOption>
let refuse: (() => Response | Promise<Response>) | null
let saves: { to: string; as: string; notes: string; keepalive: boolean }[]
let asked: string[]
/** Who each request but the one that asks who it is was meant for. */
let meantFor: (string | null)[]

const server = vi.fn<typeof fetch>(async (address, how) => {
  asked.push(`${how?.method} ${address}`)
  const person = new Headers(how?.headers).get('X-Kitchen-Person')
  if (address !== '/api/me') meantFor.push(person)
  if (!signedIn) return answer(401)
  if (person !== null && person !== signedIn.id) return answer(401, { detail: 'Someone else is signed in with this browser now.', code: 'someoneElse' })
  if (address === '/api/me') return answer(200, signedIn)
  const id = String(address).split('/').at(-1)!
  if (how?.method === 'GET') return answer(200, Object.entries(kept).map(([id, option]) => ({ id, roomId: 'r1', updatedAt: '', option })))
  const option = JSON.parse(String(how?.body)) as DesignOption
  saves.push({ to: String(address), as: signedIn.id, notes: option.notes.slice(0, 20), keepalive: how?.keepalive ?? false })
  if (refuse) return refuse()
  kept[id] = option
  return answer(200, { id, roomId: 'r1', updatedAt: '', option } satisfies StoredOption)
})

let saving: Saving
let events: SavingEvent[]
const told = (kind: SavingEvent['kind']) => events.filter(e => e.kind === kind)
const lost = () => events.reduce((sum, e) => sum + (e.kind === 'me' ? e.lost : 0), 0)
const change = (id: string, notes: string, { group = 'g1', roomId = 'r1', size = 0, person = 'jo' } = {}) =>
  saving.put({ api: kitchenApi(group, person), roomId, id, option: design(notes, size) })
/** Lets the wait after a change pass, and everything that follows from it. */
const later = () => vi.advanceTimersByTimeAsync(1000)
const offline = () => { refuse = () => { throw new TypeError('Failed to fetch') } }

beforeEach(async () => {
  vi.useFakeTimers()
  vi.stubGlobal('fetch', server)
  signedIn = jo
  kept = {}
  refuse = null
  saves = []
  asked = []
  meantFor = []
  events = []
  saving = new Saving(accountApi.me)
  await saving.check()
  saving.watch(e => events.push(e))
  asked = []
})
afterEach(() => {
  vi.unstubAllGlobals()
  vi.useRealTimers()
})

describe('saving', () => {
  it('sends only the last of several quick changes', async () => {
    change('o1', 'a')
    change('o1', 'b')
    expect(saving.status).toEqual({ waiting: 1, failing: 0 })
    await later()
    expect(saves).toEqual([{ to: '/api/groups/g1/options/o1', as: 'jo', notes: 'b', keepalive: true }])
    expect(saving.status).toEqual({ waiting: 0, failing: 0 })
  })

  it('keeps a change in the group it was made in, after another is opened', async () => {
    change('o1', 'first', { group: 'g1' })
    await kitchenApi('g2', 'jo').rooms()
    change('o2', 'second', { group: 'g2', roomId: 'r2' })
    expect(saving.status.waiting).toBe(2)
    await later()
    expect(saves.map(s => s.to)).toEqual(['/api/groups/g1/options/o1', '/api/groups/g2/options/o2'])
  })

  it('never has two saves of a design on their way at once', async () => {
    let arrive = () => {}
    refuse = () => new Promise(done => { arrive = () => { refuse = null; done(answer(200, {})) } })
    change('o1', 'a')
    await later()
    change('o1', 'b')
    await later()
    expect(saves.map(s => s.notes)).toEqual(['a'])
    arrive()
    await later()
    expect(saves.map(s => s.notes)).toEqual(['a', 'b'])
    expect(saving.status.waiting).toBe(0)
  })

  it('tries a newer change after the one before it fails', async () => {
    let fail = () => {}
    refuse = () => new Promise(done => { fail = () => { refuse = null; done(answer(500)) } })
    change('o1', 'a')
    await later()
    change('o1', 'b')
    await later()
    fail()
    await later()
    expect(saves.map(s => s.notes)).toEqual(['a', 'b'])
    expect(saving.status).toEqual({ waiting: 0, failing: 0 })
  })

  it('does not count a refused change as saved', async () => {
    let arrive = () => {}
    refuse = () => new Promise(done => { arrive = () => done(answer(409)) })
    change('o1', 'a')
    await later()
    change('o1', 'b')
    const sent = saving.send('o1')
    arrive()
    expect(await sent).toBe(false)
  })

  it.each([
    ['the server is away', offline],
    ['the server has a fault', () => { refuse = () => answer(500) }],
    ['the change is not valid yet', () => { refuse = () => answer(400, { errors: { name: ['Give it a name.'] } }) }],
  ])('keeps a change when %s, and tries again on the next', async (_, fail) => {
    fail()
    change('o1', 'a')
    await later()
    expect(saving.status).toEqual({ waiting: 1, failing: 1 })
    expect(told('failed')).toHaveLength(1)
    await vi.advanceTimersByTimeAsync(60_000)
    expect(saves).toHaveLength(1)
    refuse = null
    change('o1', 'b')
    await later()
    expect(kept.o1.notes).toBe('b')
    expect(saving.status).toEqual({ waiting: 0, failing: 0 })
  })

  it('tries again when the tab is shown again, whatever room is showing by then', async () => {
    offline()
    change('o1', 'a', { roomId: 'r1' })
    change('o2', 'b', { group: 'g2', roomId: 'r2' })
    await later()
    expect(saving.status).toEqual({ waiting: 2, failing: 2 })
    refuse = null
    await saving.back()
    expect([kept.o1.notes, kept.o2.notes]).toEqual(['a', 'b'])
    expect(saving.status).toEqual({ waiting: 0, failing: 0 })
  })

  it('saves again once you are back', async () => {
    signedIn = null
    change('o1', 'a')
    await later()
    expect(saving.status).toEqual({ waiting: 1, failing: 1 })
    await saving.back()
    expect(saving.status.waiting).toBe(1)
    signedIn = jo
    await saving.back()
    expect(saves).toEqual([{ to: '/api/groups/g1/options/o1', as: 'jo', notes: 'a', keepalive: true }])
    expect(saving.status.waiting).toBe(0)
  })

  it.each([403, 404, 409])('lets a change go when the server answers %d, and says so once', async status => {
    refuse = () => answer(status, { detail: 'Because.' })
    change('o1', 'a')
    await later()
    expect(saving.status).toEqual({ waiting: 0, failing: 0 })
    expect(told('refused')).toMatchObject([{ id: 'o1', roomId: 'r1', name: 'Galley', why: { message: 'Because.' } }])
    expect(told('failed')).toEqual([])
    await saving.back()
    await later()
    expect(saves).toHaveLength(1)
  })

  it('says whether everything was saved, before signing out', async () => {
    change('o1', 'a')
    expect(await saving.sendAll()).toBe(true)
    offline()
    change('o2', 'b')
    expect(await saving.sendAll()).toBe(false)
    saving.forget()
    await later()
    expect(saves).toHaveLength(2)
    expect(saving.status.waiting).toBe(0)
  })

  it('sends one room when it is left, and leaves the others to wait', async () => {
    change('o1', 'a', { roomId: 'r1' })
    change('o2', 'b', { roomId: 'r2' })
    await saving.sendAll('r1')
    expect(saves.map(s => s.notes)).toEqual(['a'])
  })

  it('hands over what waits when the design is deleted', async () => {
    change('o1', 'a')
    const taken = await saving.take('o1')
    await later()
    expect(saves).toEqual([])
    saving.putBack(taken!)
    await later()
    expect(kept.o1.notes).toBe('a')
    expect(await saving.take('o1')).toBeNull()
  })

  it('puts back what it handed over only if nothing newer waits', async () => {
    change('o1', 'a')
    const taken = await saving.take('o1')
    change('o1', 'b')
    saving.putBack(taken!)
    await later()
    expect(saves.map(s => s.notes)).toEqual(['b'])
  })

  it('hands over nothing until a save on its way has arrived', async () => {
    let arrive = () => {}
    refuse = () => new Promise(done => { arrive = () => done(answer(200, {})) })
    change('o1', 'a')
    await later()
    const taking = saving.take('o1')
    arrive()
    expect(await taking).toBeNull()
  })

  it('asks before what could not be saved is lost, and only about that', async () => {
    change('o1', 'a')
    expect(await saving.lossBefore('Sign out')).toBeNull()
    offline()
    change('o1', 'a')
    expect(await saving.lossBefore('Sign out')).toBe("Your last change isn't saved. Sign out anyway, and lose it?")
    change('o2', 'b', { group: 'g2', roomId: 'r2' })
    expect(await saving.lossBefore('Sign out')).toBe("2 options have changes that aren't saved. Sign out anyway, and lose them?")
    expect(await saving.lossBefore('Leave', 'g2')).toBe("Your last change isn't saved. Leave anyway, and lose it?")
    expect(await saving.lossBefore('Leave', 'g3')).toBeNull()
    saving.forget('g2')
    expect(saving.status.waiting).toBe(1)
    // One that was refused has been let go, and they have been told.
    refuse = () => answer(403)
    expect(await saving.lossBefore('Sign out')).toBeNull()
  })

  it('stops signing out when a change is refused just then, and goes on the next time', async () => {
    refuse = () => answer(403, { detail: 'Because.' })
    change('o1', 'a')
    expect(await saving.beforeSigningOut()).toEqual({ stop: true })
    expect(told('refused')).toHaveLength(1)
    expect(await saving.beforeSigningOut()).toEqual({ stop: false, ask: null })
  })

  it('asks before signing out loses a change, and stops for one refused beside it', async () => {
    offline()
    change('o1', 'a')
    expect(await saving.beforeSigningOut()).toEqual({ stop: false, ask: "Your last change isn't saved. Sign out anyway, and lose it?" })
    change('o2', 'b')
    let answers = 0
    refuse = () => (++answers === 1 ? answer(500) : answer(403))
    expect(await saving.beforeSigningOut()).toEqual({ stop: true })
  })

  it('says in words what is not saved', () => {
    expect(savingWords(true, { waiting: 0, failing: 0 })).toBe('Saved')
    expect(savingWords(true, { waiting: 2, failing: 0 })).toBe('Saving…')
    expect(savingWords(true, { waiting: 1, failing: 1 })).toBe('1 option not saved')
    expect(savingWords(false, { waiting: 0, failing: 0 })).toBe('View only')
    expect(savingWords(false, { waiting: 2, failing: 1 })).toBe('View only, 2 options not saved')
  })
})

describe('opening a room', () => {
  const load = async () => (await saving.load(kitchenApi('g1', 'jo'), 'r1')).map(o => o.option.notes)

  it('waits for saves on their way to it', async () => {
    kept = { o1: design('old') }
    let arrive = () => {}
    refuse = () => new Promise(done => { arrive = () => { kept.o1 = design('new'); refuse = null; done(answer(200, {})) } })
    change('o1', 'new')
    void saving.sendAll()
    const loading = load()
    await later()
    expect(asked.filter(a => a.startsWith('GET'))).toEqual([])
    arrive()
    expect(await loading).toEqual(['new'])
  })

  it('shows a change that still waits, not the older copy', async () => {
    kept = { o1: design('old'), o2: design('other') }
    offline()
    change('o1', 'new')
    await later()
    expect(await load()).toEqual(['new', 'other'])
  })

  it('shows a change that is saved while the older copy is on its way back', async () => {
    kept = { o1: design('old') }
    change('o1', 'new')
    const api = kitchenApi('g1', 'jo')
    const old = await api.options('r1')
    const loading = saving.load({ ...api, options: async () => { await saving.sendAll(); return old } }, 'r1')
    expect((await loading)[0].option.notes).toBe('new')
  })
})

describe('someone else signing in', () => {
  it('sends nothing of the first person as the second', async () => {
    signedIn = null
    change('o1', 'a')
    await later()
    signedIn = sam
    await saving.back()
    await later()
    expect(saves).toEqual([])
    expect(saving.status.waiting).toBe(0)
    expect(told('me').at(-1)).toMatchObject({ me: { id: 'sam' }, lost: 1 })

    change('o2', 'mine', { person: 'sam' })
    await later()
    expect(saves).toMatchObject([{ as: 'sam', notes: 'mine' }])
    expect(meantFor).toEqual(['jo', 'sam'])
  })

  it('keeps nothing of the first person in what the second changes', async () => {
    change('o1', 'a')
    signedIn = sam
    change('o1', 'b', { person: 'sam' })
    await later()
    expect(saves).toMatchObject([{ as: 'sam', notes: 'b' }])
    expect(meantFor).toEqual(['sam'])
    expect(saving.status).toEqual({ waiting: 0, failing: 0 })
    expect(lost()).toBe(1)
  })

  it('leaves what the second changes alone when the first save of the design comes back', async () => {
    let arrive = () => {}
    refuse = () => new Promise(done => { arrive = () => { refuse = null; done(answer(200, {})) } })
    change('o1', 'a')
    await later()
    signedIn = sam
    change('o1', 'b', { person: 'sam' })
    arrive()
    await later()
    expect(saves.map(s => [s.as, s.notes])).toEqual([['jo', 'a'], ['sam', 'b']])
    expect(saving.status.waiting).toBe(0)
    // It arrived, so nothing was let go.
    expect(lost()).toBe(0)
  })

  it('counts the first change as let go when it was on its way and did not arrive', async () => {
    let fail = () => {}
    refuse = () => new Promise(done => { fail = () => { refuse = null; done(answer(500)) } })
    change('o1', 'a')
    await later()
    signedIn = sam
    change('o1', 'b', { person: 'sam' })
    fail()
    await later()
    expect(saves.map(s => [s.as, s.notes])).toEqual([['jo', 'a'], ['sam', 'b']])
    expect(lost()).toBe(1)
    await saving.check()
    expect(lost()).toBe(1)
  })

  it('is told to whoever is here now, and so is every change that was let go', () => {
    expect(whoIsHereNow(jo, null, 0)).toBeNull()
    expect(whoIsHereNow(jo, 'jo', 0)).toBeNull()
    expect(whoIsHereNow(jo, 'jo', 1)).toBe("A change made with another account wasn't saved.")
    expect(whoIsHereNow(jo, null, 2)).toBe("Changes to 2 options made with another account weren't saved.")
    expect(whoIsHereNow(jo, 'sam', 0)).toBe("You're signed in as Jo Smith now.")
    expect(whoIsHereNow({ ...jo, name: '' }, 'sam', 1)).toBe("You're signed in as jo@example.test now. A change made with another account wasn't saved.")
  })

  it('finds out from the server, and then asks who it is', async () => {
    signedIn = sam
    change('o1', 'a')
    change('o2', 'b')
    await later()
    expect(saves).toEqual([])
    expect(asked.filter(a => a === 'GET /api/me')).toHaveLength(1)
    expect(told('me')).toMatchObject([{ me: { id: 'sam' }, lost: 2 }])
    expect(told('failed')).toEqual([])
    expect(saving.status.waiting).toBe(0)
  })

  it('never sends a newer change as someone else, whenever they sign in', async () => {
    let arrive = () => {}
    refuse = () => new Promise(done => { arrive = () => { refuse = () => answer(500); done(answer(200, {})) } })
    change('o1', 'a')
    await later()
    change('o1', 'b')
    // The page is left, and then the first arrives and the newer one fails.
    void saving.sendAll()
    arrive()
    await later()
    expect(saves.map(s => [s.as, s.notes])).toEqual([['jo', 'a'], ['jo', 'b']])
    refuse = null
    signedIn = sam
    await Promise.all([saving.sendAll(), saving.back()])
    await later()
    expect(saves).toHaveLength(2)
    expect(new Set(meantFor)).toEqual(new Set(['jo']))
    // Asked once for the refusal and perhaps again for coming back, and the change is counted once.
    expect(lost()).toBe(1)
    expect(saving.status.waiting).toBe(0)
  })

  it('keeps the change when it turns out to be the same person after all', async () => {
    signedIn = sam
    change('o1', 'a')
    const sent = saving.send('o1')
    signedIn = jo
    expect(await sent).toBe(false)
    expect(saving.status).toEqual({ waiting: 1, failing: 1 })
    await saving.back()
    expect(saves).toMatchObject([{ as: 'jo', notes: 'a' }])
  })

  it('cannot save as someone else as the page closes', async () => {
    signedIn = sam
    change('o1', 'a')
    void saving.sendAll()
    expect(server.mock.lastCall![1]).toMatchObject({ keepalive: true, headers: { 'X-Kitchen-Person': 'jo' } })
    await later()
    expect(saves).toEqual([])
    expect(kept).toEqual({})
  })
})

describe('closing the page', () => {
  it('sends everything at once', () => {
    change('o1', 'a')
    change('o2', 'b')
    expect(saving.wouldLose()).toBe(false)
    void saving.sendAll()
    expect(saves.map(s => [s.notes, s.keepalive])).toEqual([['a', true], ['b', true]])
  })

  it('warns about a newer change behind one on its way, and does not race it', async () => {
    refuse = () => new Promise(() => {})
    change('o1', 'a')
    await later()
    expect(saving.wouldLose()).toBe(false)
    change('o1', 'b')
    expect(saving.wouldLose()).toBe(true)
    void saving.sendAll()
    await later()
    expect(saves.map(s => s.notes)).toEqual(['a'])
  })

  it('warns about a design too big to send by then, and sends it in the ordinary way', async () => {
    change('o1', 'big', { size: 70_000 })
    expect(saving.wouldLose()).toBe(true)
    await saving.sendAll()
    expect(saves).toMatchObject([{ keepalive: false }])
    expect(saving.wouldLose()).toBe(false)
  })

  it('counts what all of them come to', () => {
    change('o1', 'a', { size: 40_000 })
    expect(saving.wouldLose()).toBe(false)
    change('o2', 'b', { size: 40_000 })
    expect(saving.wouldLose()).toBe(true)
    void saving.sendAll()
    expect(saves.map(s => s.keepalive)).toEqual([true, false])
  })

  it('warns about one that the browser would cut off, until it arrives', async () => {
    const arrive: (() => void)[] = []
    refuse = () => new Promise(done => arrive.push(() => done(answer(200, {}))))
    change('o1', 'a', { size: 40_000 })
    change('o2', 'b', { size: 40_000 })
    void saving.sendAll()
    expect(saves.map(s => s.keepalive)).toEqual([true, false])
    arrive[0]()
    await later()
    // By size alone, what is left would fit.
    expect(saving.status.waiting).toBe(1)
    expect(saving.wouldLose()).toBe(true)
    arrive[1]()
    await later()
    expect(saving.wouldLose()).toBe(false)
  })

  it('warns about a change that keeps failing', async () => {
    offline()
    change('o1', 'a')
    await later()
    expect(saving.wouldLose()).toBe(true)
  })
})
