import { SomeoneElseError, type KitchenApi, type Me } from './api'
import type { DesignOption, StoredOption } from './model'

const DELAY = 500
/** Browsers let a closing page send 64 KB in all. This leaves room for what goes with each design. */
const CLOSING_LIMIT = 60_000

/** A design as it is on the page. The `api` is that of whoever changed it, in the group it was changed in. */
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
  /** It is on its way in a request that the browser stops if the page closes. */
  mayBeCut?: boolean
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
  /** Designs that gave way to someone else's change, until they are told. */
  #gaveWay = 0
  #listeners = new Set<(event: SavingEvent) => void>()
  #checking: Promise<Me> | null = null
  #whoIsIt: () => Promise<Me>

  constructor(whoIsIt: () => Promise<Me>) { this.#whoIsIt = whoIsIt }

  watch = (listener: (event: SavingEvent) => void) => {
    this.#listeners.add(listener)
    return () => { this.#listeners.delete(listener) }
  }

  put({ api, roomId, id, option }: Change) {
    const waiting = this.#waiting.get(id)
    clearTimeout(waiting?.timer)
    // What someone else changed is not this person's to save.
    const isTheirs = waiting?.api.person === api.person
    if (waiting && !isTheirs) void this.#giveWay(waiting)
    const change: Waiting = isTheirs ? waiting! : { api, roomId, id, option, failed: false }
    change.option = option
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
  async deliver(change: Change & Pick<Waiting, 'mayBeCut'>): Promise<StoredOption> {
    const { api, roomId, id, option } = change
    const size = sizeOf(option)
    // Then the browser finishes sending it even if the page closes.
    const keepalive = this.#closingSize + size <= CLOSING_LIMIT
    if (keepalive) this.#closingSize += size
    change.mayBeCut = !keepalive
    const sent = api.saveOption(id, option, keepalive)
    this.#onTheirWay.set(sent, roomId)
    try {
      return await sent
    } finally {
      this.#onTheirWay.delete(sent)
      if (keepalive) this.#closingSize -= size
      change.mayBeCut = false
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

  /** Takes a design out before it is deleted, once nothing of it is on its way. Gives what waited, if anything did. */
  async take(id: string): Promise<Change | null> {
    for (let change; (change = this.#waiting.get(id));) {
      clearTimeout(change.timer)
      if (!change.sending) {
        this.#letGo([change])
        return change
      }
      await change.sending
    }
    return null
  }

  /** Puts back what was taken, because the design stays after all. Anything newer stays instead. */
  putBack(taken: Change) {
    if (!this.#waiting.has(taken.id)) this.put(taken)
  }

  /**
   * Sends everything, and gives what to ask before doing something that loses what is left, in one group or in all.
   * null means that nothing would be lost.
   */
  async lossBefore(what: string, groupId?: string): Promise<string | null> {
    await this.sendAll()
    const { length } = this.#of(groupId)
    if (!length) return null
    return length === 1 ? `Your last change isn't saved. ${what} anyway, and lose it?`
      : `${length} options have changes that aren't saved. ${what} anyway, and lose them?`
  }

  /**
   * Sends everything before signing out. It stops when a change is refused just then, so that they can read why. By the
   * next time that change is gone. Otherwise `ask` is what `lossBefore` gives.
   */
  async beforeSigningOut(): Promise<{ stop: true } | { stop: false; ask: string | null }> {
    let refused = false
    const stopWatching = this.watch(event => { if (event.kind === 'refused') refused = true })
    try {
      const ask = await this.lossBefore('Sign out')
      return refused ? { stop: true } : { stop: false, ask }
    } finally {
      stopWatching()
    }
  }

  /** Lets go of what waits in a group that is no longer theirs, or of everything after signing out. */
  forget(groupId?: string) { this.#letGo(this.#of(groupId)) }

  /** Asks who is signed in, and lets go of what anyone else changed. */
  check(): Promise<Me> {
    return this.#checking ??= this.#ask().finally(() => { this.#checking = null })
  }

  async #ask() {
    const me = await this.#whoIsIt()
    const others = this.#of().filter(c => c.api.person !== me.id)
    const lost = others.length + this.#gaveWay
    this.#gaveWay = 0
    this.#letGo(others)
    this.#tell({ kind: 'me', me, lost })
    return me
  }

  /** Counts a change as let go because someone else has changed the design, unless it is on its way and arrives. */
  async #giveWay(change: Waiting) {
    if (change.sent === change.option && await change.sending) return
    this.#gaveWay++
    await this.check().catch(() => { /* They are told once it is known who is here. */ })
  }

  /** The page is in front again. Who is signed in, and what they can do, may have changed. */
  async back() {
    await this.check().catch(() => { /* What waits says why when it is tried. */ })
    await this.sendAll()
  }

  /** Whether closing the page now could lose a change, even if everything is sent. */
  wouldLose(): boolean {
    const changes = this.#of()
    // One behind another of the same design can't go until that arrives.
    return changes.some(c => c.failed || c.mayBeCut || (c.sending && c.sent !== c.option))
      || changes.reduce((sum, c) => sum + sizeOf(c.option), 0) > CLOSING_LIMIT
  }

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
      // Then this is let go, unless they have signed in again by now.
      if (e instanceof SomeoneElseError) await this.check().catch(() => { /* Tried again later. */ })
      // It may have been taken out or let go by now.
      if (!this.#isWaiting(change)) return false
      if (isRefusal(e)) {
        this.#letGo([change])
        this.#tell({ kind: 'refused', id: change.id, roomId: change.roomId, name: option.name, why: e })
      } else {
        change.failed = true
        this.#tell({ kind: 'failed', why: e as Error })
      }
      return false
    } finally {
      change.sent = change.sending = undefined
      this.#count()
    }
  }

  #of(groupId?: string) { return [...this.#waiting.values()].filter(c => !groupId || c.api.groupId === groupId) }

  #letGo(changes: Waiting[]) {
    for (const { id, timer } of changes) {
      clearTimeout(timer)
      this.#waiting.delete(id)
    }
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

/** What to tell them once it is known who is signed in. `before` is who it was, and `lost` how many designs were let go. */
export function whoIsHereNow(me: Me, before: string | null, lost: number): string | null {
  const words = [
    before !== null && before !== me.id && `You're signed in as ${me.name || me.email} now.`,
    lost > 0 && (lost === 1 ? "A change made with another account wasn't saved."
      : `Changes to ${lost} options made with another account weren't saved.`),
  ].filter(Boolean)
  return words.length ? words.join(' ') : null
}

/** What the header says about it. */
export function savingWords(canEdit: boolean, { waiting, failing }: SavingStatus): string {
  const words = failing ? `${waiting} option${waiting === 1 ? '' : 's'} not saved` : waiting ? 'Saving…' : canEdit ? 'Saved' : ''
  return canEdit ? words : ['View only', words].filter(Boolean).join(', ')
}
