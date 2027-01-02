import { SignedOutError, type KitchenApi, type Me } from './api'
import type { DesignOption, StoredOption } from './model'

const DELAY = 500
/** Browsers let a closing page send 64 KB in all. This leaves room for what goes with each design. */
const CLOSING_LIMIT = 60_000

/** A design as it is on the page. The `api` is that of the group it was changed in. */
export type Change = { api: KitchenApi; roomId: string; id: string; option: DesignOption }

/** How many designs aren't saved yet, in every group and room, and how many of those have been tried. */
export type SavingStatus = { waiting: number; failing: number }

export type SavingEvent =
  | { kind: 'status' }
  /** It stays, and is tried again. */
  | { kind: 'failed'; why: Error }
  /** It will never be saved, so it has been let go. */
  | { kind: 'refused'; id: string; roomId: string; name: string; why: Error }
  /** Who is signed in now. `lost` is how many designs were let go because it is someone else. */
  | { kind: 'me'; me: Me; lost: number }

type Waiting = Change & {
  timer?: ReturnType<typeof setTimeout>
  failed: boolean
  /** The design that is on its way, and whether it arrived. */
  sent?: DesignOption
  sending?: Promise<boolean>
}

const sizeOf = (option: DesignOption) => new TextEncoder().encode(JSON.stringify(option)).length
const isRefusal = (e: unknown): e is Error & { status: number } => [403, 404, 409].includes((e as { status?: number }).status ?? 0)

/**
 * Saves each design to the server shortly after it changes. It outlives the planner, so a change that couldn't be
 * saved is kept while another room or group is open. It is tried again on the next change to that design, when the
 * page is shown again, and after signing in again.
 */
export class Saving {
  status: SavingStatus = { waiting: 0, failing: 0 }
  #waiting = new Map<string, Waiting>()
  #onTheirWay = new Map<Promise<unknown>, string>()
  #closingSize = 0
  #listeners = new Set<(event: SavingEvent) => void>()
  #person: string | null = null
  // Someone else can sign in with this browser while the page isn't in front. Each time that could have happened is
  // counted, and nothing is sent until who it is has been asked since.
  #doubts = 1
  #settled = 0
  #checking: Promise<Me> | null = null
  #whoIsIt: () => Promise<Me>

  constructor(whoIsIt: () => Promise<Me>) { this.#whoIsIt = whoIsIt }

  watch = (listener: (event: SavingEvent) => void) => {
    this.#listeners.add(listener)
    return () => { this.#listeners.delete(listener) }
  }

  put({ api, roomId, id, option }: Change) {
    const change: Waiting = this.#waiting.get(id) ?? { api, roomId, id, option, failed: false }
    change.option = option
    clearTimeout(change.timer)
    change.timer = setTimeout(() => void this.send(id), DELAY)
    this.#waiting.set(id, change)
    this.#count()
  }

  /** Sends a design's change now, if it has one. False means that it isn't saved. */
  async send(id: string): Promise<boolean> {
    for (let change; (change = this.#waiting.get(id));) {
      clearTimeout(change.timer)
      const isOlder = change.sending !== undefined && change.sent !== change.option
      const saved = await (change.sending ?? this.#start(change))
      // A newer change gets its own try when the one before it fails.
      if (!saved && !(isOlder && this.#isWaiting(change))) return false
    }
    return true
  }

  /** Sends everything that waits, or only what is in one room. False means that something isn't saved. */
  async sendAll(roomId?: string): Promise<boolean> {
    const ids = [...this.#waiting.values()].filter(c => !roomId || c.roomId === roomId).map(c => c.id)
    return (await Promise.all(ids.map(id => this.send(id)))).every(Boolean)
  }

  /** Saves a design by itself, without keeping it if that fails. */
  async deliver({ api, roomId, id, option }: Change): Promise<StoredOption> {
    if (this.#inDoubt) {
      const person = this.#person
      await this.check()
      if (this.#person !== person) throw new Error('Someone else has signed in.')
    }
    const size = sizeOf(option)
    // Then the browser finishes sending it even if the page closes.
    const keepalive = this.#closingSize + size <= CLOSING_LIMIT
    if (keepalive) this.#closingSize += size
    const sent = api.saveOption(id, option, keepalive)
    this.#onTheirWay.set(sent, roomId)
    try {
      return await sent
    } finally {
      this.#onTheirWay.delete(sent)
      if (keepalive) this.#closingSize -= size
    }
  }

  /** A room's designs as they will be once everything is saved. */
  async load(api: KitchenApi, roomId: string): Promise<StoredOption[]> {
    await Promise.allSettled([...this.#onTheirWay].filter(([, room]) => room === roomId).map(([sent]) => sent))
    const here = () => [...this.#waiting.values()].filter(c => c.roomId === roomId).map(c => [c.id, c.option] as const)
    // What waits now may be saved before the answer comes, and too late to be in it.
    const before = here()
    const found = await api.options(roomId)
    const newer = new Map([...before, ...here()])
    return found.map(o => ({ ...o, option: newer.get(o.id) ?? o.option }))
  }

  /** Takes a design out before it is deleted. Put back what this gives if the design stays after all. */
  async take(id: string): Promise<Change | null> {
    const change = this.#waiting.get(id)
    if (!change) return null
    clearTimeout(change.timer)
    this.#waiting.delete(id)
    this.#count()
    const { sent, sending, api, roomId, option } = change
    return (await sending) && sent === option ? null : { api, roomId, id, option }
  }

  /** Lets everything go, after signing out. */
  forget() {
    this.#clear()
    this.#person = null
    this.doubt()
  }

  /** Nothing more is sent until who is signed in has been asked again. */
  doubt() { this.#doubts++ }

  /** Asks who is signed in. Changes made by anyone else are let go, never sent. */
  check(): Promise<Me> {
    return this.#checking ??= this.#ask().finally(() => { this.#checking = null })
  }

  async #ask() {
    const doubts = this.#doubts
    const me = await this.#whoIsIt()
    const lost = this.#person === null || this.#person === me.id ? 0 : this.#waiting.size
    if (lost) this.#clear()
    this.#person = me.id
    this.#settled = doubts
    this.#tell({ kind: 'me', me, lost })
    return me
  }

  /** The page is no longer in front. */
  away() {
    void this.sendAll()
    this.doubt()
  }

  /** The page is in front again. */
  async back() {
    try {
      if (this.#inDoubt) await this.check()
    } catch {
      // What waits says why when it is tried.
    }
    await this.sendAll()
  }

  /** Sends what it can as the page closes, when there is no time to wait for an answer. */
  leave() {
    if (this.#inDoubt) return
    for (const change of this.#waiting.values()) {
      clearTimeout(change.timer)
      if (change.sent !== change.option) void this.#start(change)
    }
  }

  /** Whether closing the page now could lose a change. */
  wouldLose(): boolean {
    const changes = [...this.#waiting.values()]
    return changes.length > 0 && (this.#inDoubt || changes.some(c => c.failed)
      || changes.reduce((sum, c) => sum + sizeOf(c.option), 0) > CLOSING_LIMIT)
  }

  get #inDoubt() { return this.#settled !== this.#doubts }

  #start(change: Waiting) { return change.sending = this.#try(change) }

  async #try(change: Waiting): Promise<boolean> {
    const { option } = change
    change.sent = option
    try {
      await this.deliver(change)
      change.failed = false
      if (change.option === option && this.#isWaiting(change)) this.#waiting.delete(change.id)
      return true
    } catch (e) {
      if (e instanceof SignedOutError) this.doubt()
      // It may have been taken out or let go by now.
      if (!this.#isWaiting(change)) return false
      if (isRefusal(e)) {
        clearTimeout(change.timer)
        this.#waiting.delete(change.id)
        this.#tell({ kind: 'refused', id: change.id, roomId: change.roomId, name: option.name, why: e })
      } else {
        change.failed = true
        this.#tell({ kind: 'failed', why: e as Error })
      }
      return false
    } finally {
      // Unless a newer one left without waiting for this.
      if (change.sent === option) change.sent = change.sending = undefined
      this.#count()
    }
  }

  #clear() {
    for (const { timer } of this.#waiting.values()) clearTimeout(timer)
    this.#waiting.clear()
    this.#count()
  }

  #isWaiting(change: Waiting) { return this.#waiting.get(change.id) === change }

  #count() {
    const waiting = this.#waiting.size, failing = [...this.#waiting.values()].filter(c => c.failed).length
    if (waiting === this.status.waiting && failing === this.status.failing) return
    this.status = { waiting, failing }
    this.#tell({ kind: 'status' })
  }

  #tell(event: SavingEvent) { for (const listener of [...this.#listeners]) listener(event) }
}

/** What the header says about it. */
export function savingWords(canEdit: boolean, { waiting, failing }: SavingStatus): string {
  const words = failing ? `${waiting} option${waiting === 1 ? '' : 's'} not saved` : waiting ? 'Saving…' : canEdit ? 'Saved' : ''
  return canEdit ? words : ['View only', words].filter(Boolean).join(', ')
}
