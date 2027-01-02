import { lazy, Suspense, useCallback, useEffect, useMemo, useRef, useState, useSyncExternalStore, type ReactNode } from 'react'
import { AdminView } from './AdminView'
import { accountApi, SignedOutError, SomeoneElseError, watchSession, type Look, type Me } from './api'
import { catalogue, makePlacement } from './catalogue'
import { figuresFor, findProblems, priceOf } from './checks'
import { FinishesEditor, NameField, UnitEditor } from './Inspector'
import { InvitePage } from './InvitePage'
import { readKitchenFile } from './kitchenFile'
import { isInset, type DesignOption, type KitchenFile, type Placement, type Product, type StoredRoom } from './model'
import { failedSignIn, isInvitePage, noteAddress, pageInAddress, roomInAddress, signInAddress, tokenInAddress, type Page } from './pages'
import { GetScanner, PeopleView } from './PeopleView'
import { PlanView } from './PlanView'
import { ProductPanel } from './ProductPanel'
import { money, placeProduct, replaceWith } from './products'
import { Saving, savingWords, whoIsHereNow } from './saving'
import { canOpenRoom, GroupProvider, groupToShow, mayStillWork, SessionContext, signedInScreen, useGroup, useLoad, useSavingStatus, useSession, type Group, type OnError } from './session'
import { useOptions } from './useOptions'
import { CameraLink, View3D, type View3DHandle, type Viewpoint } from './View3D'

/** Loaded when first opened, as reading formatted text takes a lot of code. */
const NotesView = lazy(() => import('./NotesView'))

const watchAddress = (changed: () => void) => {
  window.addEventListener('hashchange', changed)
  return () => window.removeEventListener('hashchange', changed)
}

const useHash = () => useSyncExternalStore(watchAddress, () => window.location.hash)

/** Which room was open last in a group is kept under this. */
const lastRoomIn = (groupId: string) => `room ${groupId}`

const metres = (mm: number) => `${(mm / 1000).toFixed(1)} m`

/** Where an invitation is kept while someone signs in. Only this tab has it. */
const INVITATION = 'invitation'
/** What it was when it was last looked at. */
const INVITATION_STATE = 'invitationState'

const forgetInvitation = () => { for (const key of [INVITATION, INVITATION_STATE]) sessionStorage.removeItem(key) }

/** Moves an invitation out of the address, so that it isn't seen or shared by accident. */
function takeInvitation(): string | null {
  const token = tokenInAddress(window.location)
  if (token) {
    // Nothing is known yet about another link.
    if (token !== sessionStorage.getItem(INVITATION)) sessionStorage.removeItem(INVITATION_STATE)
    sessionStorage.setItem(INVITATION, token)
    window.history.replaceState(null, '', window.location.pathname + window.location.search)
  }
  return token ?? sessionStorage.getItem(INVITATION)
}

/** What can't be saved for now, and is tried again. It goes away once everything is saved. */
const NOT_SAVED = 'not saved'

/** Decides what to show: signing in, an invitation, or a page of one of their groups. */
export function App() {
  // null is signed out, and undefined is not known yet.
  const [me, setMe] = useState<Me | null>()
  const [cannotAsk, setCannotAsk] = useState(false)
  /** Who was here last, to notice when it is someone else. */
  const last = useRef<string | null>(null)
  /** The session ended while they were here. What they were doing stays on the page. */
  const [ended, setEnded] = useState(false)
  const [checks, setChecks] = useState(0)
  const [leaving, setLeaving] = useState(false)
  const [groupId, setGroupId] = useState<string | null>(() => localStorage.getItem('group'))
  const [messages, setMessages] = useState<{ about: string; text: string }[]>([])
  const [saving] = useState(() => new Saving(accountApi.me))
  const [invitation, setInvitation] = useState(takeInvitation)
  const [invitationState, setInvitationState] = useState(() => sessionStorage.getItem(INVITATION_STATE) as Look['state'] | null)
  const isInvitation = isInvitePage(window.location.pathname)
  const isInvited = invitation !== null && mayStillWork(invitationState, !!me)

  const clear = useCallback((about: string) => setMessages(all => (all.some(m => m.about === about) ? all.filter(m => m.about !== about) : all)), [])
  const onError: OnError = useCallback((why, about) => {
    // Said once for the whole page.
    if (why instanceof SignedOutError || why instanceof SomeoneElseError) return
    const text = why instanceof Error ? why.message : why
    setMessages(all => [...all.filter(m => m.about !== (about ?? text)), { about: about ?? text, text }])
  }, [])

  const check = useCallback(() => saving.check().then(() => setCannotAsk(false), e => {
    setCannotAsk(true)
    onError(e)
  }), [saving, onError])

  useEffect(() => {
    // A second link opened in the same tab changes only the part after the #.
    const opened = () => { if (tokenInAddress(window.location)) setInvitation(takeInvitation()) }
    window.addEventListener('hashchange', opened)
    return () => window.removeEventListener('hashchange', opened)
  }, [])

  useEffect(() => {
    const address = failedSignIn(window.location.href)
    if (address === null) return
    window.history.replaceState(null, '', address)
    onError("You couldn't be signed in. Try again in a few minutes. If it keeps happening, ask the person who runs this site.")
  }, [onError])

  useEffect(() => {
    const stopWatching = [
      watchSession(change => {
        if (change === 'someoneElse') {
          void check()
          return
        }
        // An invitation starts again with signing in. Anything else stays as it is.
        setMe(now => (isInvitation ? null : now ?? null))
        setEnded(true)
      }),
      saving.watch(event => {
        if (event.kind === 'status' && !saving.status.failing) clear(NOT_SAVED)
        if (event.kind === 'failed' && !(event.why instanceof SignedOutError)) onError(`Your last change isn't saved. ${event.why.message}`, NOT_SAVED)
        if (event.kind === 'refused') {
          onError(`Your last change to "${event.name}" can't be saved. ${event.why.message}`)
          // What they can do in the group may have changed.
          void check()
        }
        if (event.kind === 'me') {
          setMe(event.me)
          setEnded(false)
          setChecks(n => n + 1)
          const words = whoIsHereNow(event.me, last.current, event.lost)
          if (words) onError(words)
          last.current = event.me.id
        }
      }),
    ]
    void check()
    return () => { for (const stop of stopWatching) stop() }
  }, [saving, check, clear, onError, isInvitation])

  useEffect(() => {
    const send = () => void saving.sendAll(), back = () => void saving.back()
    // Hidden may be the last that is heard of a page on a phone.
    const shownOrHidden = () => (document.visibilityState === 'hidden' ? send() : back())
    const closing = (e: BeforeUnloadEvent) => {
      if (!saving.wouldLose()) return
      // The browser asks them to stay. This may be done before they answer.
      send()
      e.preventDefault()
    }
    document.addEventListener('visibilitychange', shownOrHidden)
    window.addEventListener('focus', back)
    window.addEventListener('pagehide', send)
    window.addEventListener('beforeunload', closing)
    return () => {
      document.removeEventListener('visibilitychange', shownOrHidden)
      window.removeEventListener('focus', back)
      window.removeEventListener('pagehide', send)
      window.removeEventListener('beforeunload', closing)
    }
  }, [saving])

  const openGroup = (id: string) => {
    localStorage.setItem('group', id)
    setGroupId(id)
  }

  const looked = (state: Look['state']) => {
    sessionStorage.setItem(INVITATION_STATE, state)
    setInvitationState(state)
  }

  const openInvited = (id: string, accepted: boolean) => {
    if (accepted) forgetInvitation()
    localStorage.setItem('group', id)
    window.location.replace('/')
  }

  const person = me?.id
  const signOut = useCallback(async () => {
    // Nothing can be changed from here on, or it would be lost.
    setLeaving(true)
    try {
      const before = await saving.beforeSigningOut()
      if (before.stop || (before.ask && !window.confirm(before.ask))) return
      const { url } = await accountApi.signOut(person!)
      saving.forget()
      last.current = null
      if (!isInvitation) {
        forgetInvitation()
        setInvitation(null)
      }
      setMe(null)
      window.location.assign(url)
    } catch (e) {
      onError(e as Error)
    } finally {
      setLeaving(false)
    }
  }, [saving, person, onError, isInvitation])

  const session = useMemo(() => me && { me, saving, checks, refresh: check, signOut: () => void signOut(), isInvited },
    [me, saving, checks, check, signOut, isInvited])

  return (
    <div className="app" inert={leaving}>
      {me && ended && (
        <div className="error" role="alert">
          You've been signed out. Sign in again, then carry on here. Your last change is still on this page.
          <a className="button" href="/sign-in" target="_blank">Sign in</a>
        </div>
      )}
      {messages.map(({ about, text }) => (
        <div key={about} className="error" role="alert">{text}<button onClick={() => clear(about)}>Dismiss</button></div>
      ))}
      {me === undefined ? cannotAsk && <main className="empty"><button onClick={() => void check()}>Try again</button></main>
        : isInvitation ? (
          <InvitePage token={invitation} me={me} onLooked={looked} onOpen={openInvited} onAnotherAccount={() => void signOut()} />
        ) : me === null ? <SignedOut isInvited={isInvited} />
        : session && (
          <SessionContext value={session}>
            <SignedIn key={session.me.id} groupId={groupId} onGroup={openGroup} onError={onError} onSuccess={clear} />
          </SessionContext>
        )}
    </div>
  )
}

/** Signing out to use another account comes back to the front page, with the invitation still to be used. */
const OpenInvitation = () => <a className="button" href="/invite">Open your invitation</a>

function SignedOut({ isInvited }: { isInvited: boolean }) {
  const hash = useHash()
  return (
    <main className="welcome">
      <h1>Kitchen planner</h1>
      <p className="lead">Sign in to see your kitchen.</p>
      <div className="buttons"><a className="button primary" href={signInAddress(hash)}>Sign in</a>{isInvited && <OpenInvitation />}</div>
      <p className="quiet">Forgotten your password? Ask the person who runs this site for a new one.</p>
      <p className="quiet"><a href="/privacy">Privacy</a></p>
    </main>
  )
}

function NoGroup() {
  const { me, signOut, isInvited } = useSession()
  return (
    <main className="welcome">
      <h1>Kitchen planner</h1>
      <p className="lead">You need an invitation. Ask someone to send you a link, then open it.</p>
      <div className="buttons">
        {isInvited && <OpenInvitation />}
        <button onClick={signOut}>Sign out</button>
      </div>
      <p className="who">You're signed in as {me.name || me.email}.</p>
    </main>
  )
}

/**
 * Chooses the room that the address asks for, if it is theirs, and then the address is the planner's own again. The
 * planner opens after that, so that it loads a room that was only just sent.
 */
function OpenRoom({ hash, onGroup, onError }: { hash: string; onGroup: (id: string) => void; onError: OnError }) {
  const { me, checks } = useSession()
  useEffect(() => {
    let current = true
    const { groupId, roomId } = roomInAddress(hash)!
    const open = async () => {
      try {
        const isThere = await canOpenRoom(me, { groupId, roomId })
        if (!current) return
        if (isThere) {
          localStorage.setItem(lastRoomIn(groupId), roomId)
          onGroup(groupId)
        } else onError("That room isn't there, or you can't see it.")
      } catch (e) {
        // Once they have signed in again, this is tried again.
        if (!current || e instanceof SignedOutError || e instanceof SomeoneElseError) return
        onError(e as Error)
      }
      window.history.replaceState(null, '', window.location.pathname + window.location.search)
      window.dispatchEvent(new HashChangeEvent('hashchange'))
    }
    void open()
    return () => { current = false }
  }, [hash, checks])
  return <main className="empty"><p role="status">Opening the room…</p></main>
}

function SignedIn({ groupId, onGroup, onError, onSuccess }: {
  groupId: string | null; onGroup: (id: string) => void; onError: OnError; onSuccess: (about: string) => void
}) {
  const { me } = useSession()
  const hash = useHash()
  const page = pageInAddress(hash)
  const group = groupToShow(me.groups, groupId)
  const screen = signedInScreen(me)
  if (roomInAddress(hash)) return <OpenRoom hash={hash} onGroup={onGroup} onError={onError} />
  // Whatever the address asks for, as the other pages belong to a group.
  if (screen === 'admin') return <><Header page="admin" group={null} /><AdminView onError={onError} /></>
  if (screen === 'noGroup' || !group) return <NoGroup />
  const admin = page.page === 'admin' && me.admin && <AdminView onError={onError} />
  return (
    <GroupProvider group={group}>
      {/* Starts again for each group, so that one group's rooms are never asked for in another. */}
      <Kitchens key={group.id} page={page} onError={onError} onSuccess={onSuccess} instead={
        page.page === 'notes' ? <Suspense fallback={<main className="empty" />}><NotesView chosen={page.note} onError={onError} /></Suspense>
          : page.page === 'people' ? <PeopleView onError={onError} />
          : admin || null
      }>
        {me.groups.length > 1 && (
          <select aria-label="Group" value={group.id} onChange={e => onGroup(e.target.value)}>
            {me.groups.map(g => <option key={g.id} value={g.id}>{g.name}</option>)}
          </select>
        )}
      </Kitchens>
    </GroupProvider>
  )
}

/** `children` is what belongs to the plan: the choice of room, and so on. */
function Header({ page, group, children }: { page: Page['page']; group: Group | null; children?: ReactNode }) {
  const { me, signOut, isInvited } = useSession()
  const status = useSavingStatus()
  const links = [
    ...(group ? [['notes', 'Notes', noteAddress()], ['people', 'People', '#people']] : []),
    ...(me.admin ? [['admin', 'Admin', '#admin']] : []),
  ]
  return (
    <header>
      <h1>Kitchen planner</h1>
      {children}
      {group && page !== 'planner' && <a className="button" href="#">Back to the plan</a>}
      {links.map(([to, name, address]) => <a key={to} className="button" href={address} aria-current={page === to ? 'page' : undefined}>{name}</a>)}
      {isInvited && <OpenInvitation />}
      <div className="end">
        <span className="status" role="status">{(group || status.waiting > 0) && savingWords(group?.canEdit ?? true, status)}</span>
        <Account name={me.name || me.email} email={me.email} onSignOut={signOut} />
      </div>
    </header>
  )
}

function Account({ name, email, onSignOut }: { name: string; email: string; onSignOut: () => void }) {
  const menu = useRef<HTMLDetailsElement>(null)
  useEffect(() => {
    const close = (e: Event) => {
      if (!menu.current?.open) return
      if (e instanceof KeyboardEvent ? e.key !== 'Escape' : menu.current.contains(e.target as Node)) return
      if (menu.current.contains(document.activeElement)) menu.current.querySelector('summary')!.focus()
      menu.current.open = false
    }
    document.addEventListener('pointerdown', close)
    document.addEventListener('keydown', close)
    return () => {
      document.removeEventListener('pointerdown', close)
      document.removeEventListener('keydown', close)
    }
  }, [])
  return (
    <details className="account" ref={menu}>
      <summary className="button">{name}</summary>
      <div>
        {name !== email && <p className="quiet">{email}</p>}
        <button onClick={onSignOut}>Sign out</button>
      </div>
    </details>
  )
}

/**
 * A group's rooms. `instead` is another page of the group, shown in place of the plan. `children` goes in the header,
 * before the choice of room.
 */
function Kitchens({ page, instead, onError, onSuccess, children }: {
  page: Page; instead: ReactNode; onError: OnError; onSuccess: (about: string) => void; children: ReactNode
}) {
  const group = useGroup()
  const { api, canEdit } = group
  const lastRoom = lastRoomIn(group.id)
  const [rooms, setRooms] = useState<StoredRoom[] | null>(null)
  const [roomId, setRoomId] = useState<string | null>(() => localStorage.getItem(lastRoom))
  const room = rooms?.find(r => r.id === roomId) ?? null

  useLoad(api.rooms, found => {
    setRooms(found)
    setRoomId(id => (found.some(r => r.id === id) ? id : found[0]?.id ?? null))
  }, onError, [api])
  useEffect(() => { if (roomId) localStorage.setItem(lastRoom, roomId) }, [lastRoom, roomId])

  const importFile = async (file: File) => {
    try {
      const kitchen = readKitchenFile(await file.text())
      const saved = await api.addRoom(kitchen.room)
      try {
        for (const option of kitchen.options) await api.addOption(saved.id, option)
      } catch (e) {
        await api.deleteRoom(saved.id)
        throw e
      }
      setRooms(r => [saved, ...(r ?? [])])
      setRoomId(saved.id)
      onSuccess('import')
    } catch (e) {
      onError(`${file.name} couldn't be imported. ${(e as Error).message}`, 'import')
    }
  }
  const importButton = canEdit && (
    <label className="button">
      Import
      <input type="file" accept=".json" onChange={e => {
        const file = e.target.files?.[0]
        if (file) void importFile(file)
        e.target.value = ''
      }} />
    </label>
  )

  if (room) {
    return (
      <Planner key={group.id + room.id} stored={room} page={page} instead={instead} onError={onError}>
        {children}
        <select aria-label="Room" value={room.id} onChange={e => setRoomId(e.target.value)}>
          {rooms!.map(r => <option key={r.id} value={r.id}>{r.room.name}</option>)}
        </select>
        {importButton}
      </Planner>
    )
  }
  return (
    <>
      <Header page={page.page} group={group}>{children}{instead && importButton}</Header>
      {instead ?? (rooms && (
        <main className="empty">
          <h1>No rooms yet</h1>
          {canEdit && <p>Import a kitchen file, or a room file shared from your phone.</p>}
          {importButton}
          {canEdit && <GetScanner />}
        </main>
      ))}
    </>
  )
}

function Planner({ stored, page, instead, onError, children }: {
  stored: StoredRoom; page: Page; instead: ReactNode; onError: OnError; children: ReactNode
}) {
  const { room } = stored
  const group = useGroup()
  const { api, canEdit } = group
  const { options, change, undo, add, copy, setLocked, remove } = useOptions(stored.id, onError)
  const [chosen, setChosen] = useState<string | null>(null)
  const [other, setOther] = useState<string | null>(null)
  const [selected, setSelected] = useState<number | null>(null)
  const [hideWallUnits, setHideWallUnits] = useState(false)
  const [link] = useState(() => new CameraLink())
  const view = useRef<View3DHandle>(null)
  const lastEdit = useRef('')

  const current = options?.find(o => o.id === chosen) ?? options?.[0] ?? null
  const compared = options?.find(o => o.id === other && o.id !== current?.id) ?? null
  const locked = !canEdit || (current?.option.locked ?? false)
  const placements = current?.option.placements ?? []
  const unit = selected === null ? null : placements[selected] ?? null
  const problems = useMemo(() => findProblems(room, placements), [room, placements])
  const troubled = useMemo(() => new Set(problems.flatMap(p => p.placements)), [problems])

  const edit = useCallback((how: (o: DesignOption) => DesignOption, key = '') => {
    if (!current) return
    // Typing in one field, or moving one slider, is a single undo step.
    change(current.id, how, key !== '' && key === lastEdit.current)
    lastEdit.current = key
  }, [change, current])

  const setPlacements = (how: (p: Placement[]) => Placement[], key = '') => edit(o => ({ ...o, placements: how(o.placements) }), key)
  const attempt = (work: Promise<unknown>) => void work.catch(onError)
  const choose = (id: string) => { setChosen(id); setSelected(null); lastEdit.current = '' }

  const deleteUnit = () => {
    if (selected === null || locked) return
    setPlacements(ps => ps.filter((_, i) => i !== selected))
    setSelected(null)
  }

  const addUnit = (make: (middle: { x: number; y: number }) => Placement) => {
    const xs = room.corners.map(c => c.x), ys = room.corners.map(c => c.y)
    const middle = { x: (Math.min(...xs) + Math.max(...xs)) / 2, y: (Math.min(...ys) + Math.max(...ys)) / 2 }
    const unit = make(middle)
    // A sink or hob goes straight into the selected unit, if there is one.
    const host = selected === null ? null : placements[selected]
    const placed = host && isInset(unit) && !isInset(host) ? { ...unit, x: host.x, y: host.y, rotation: host.rotation } : unit
    setPlacements(ps => [...ps, placed])
    setSelected(placements.length)
  }

  const replaceUnit = (product: Product) => {
    if (!unit) return
    const others = placements.filter(p => p !== unit)
    setPlacements(ps => ps.map((p, i) => (i === selected ? replaceWith(product, p, others, room.ceilingHeight) : p)))
  }

  const newOption = () => attempt(api.addOption(stored.id, { name: `Option ${(options?.length ?? 0) + 1}`, notes: '', placements: [] })
    .then(o => { add(o); choose(o.id) }))

  const exportFile = () => {
    const kitchen: KitchenFile = { room, options: options!.map(o => o.option) }
    download(new Blob([JSON.stringify(kitchen, null, 2)], { type: 'application/json' }), `${fileName(room.name)}.kitchen.json`)
  }

  useEffect(() => {
    const keys = (e: KeyboardEvent) => {
      if (instead) return
      if (e.target instanceof HTMLInputElement || e.target instanceof HTMLTextAreaElement || e.target instanceof HTMLSelectElement) return
      if ((e.metaKey || e.ctrlKey) && e.key === 'z' && current) { e.preventDefault(); undo(current.id); setSelected(null); lastEdit.current = '' }
      if (e.key === 'Delete' || e.key === 'Backspace') deleteUnit()
      if (e.key === 'Escape') setSelected(null)
    }
    window.addEventListener('keydown', keys)
    return () => window.removeEventListener('keydown', keys)
  })

  const viewButtons: [Viewpoint, string][] = [['overview', 'Overview'], ['doorway', 'From the door'], ['middle', 'Standing inside']]

  return (
    <>
      <Header page={page.page} group={group}>
        {children}
        <button onClick={exportFile} disabled={!options}>Export</button>
      </Header>
      {instead ?? <>
      <nav aria-label="Options">
        {options?.map(o => (
          <button key={o.id} className="tab" aria-current={o.id === current?.id} onClick={() => choose(o.id)}>
            {o.option.locked && <LockIcon />}{o.option.name}
          </button>
        ))}
        {canEdit && <button onClick={newOption}>New option</button>}
      </nav>

      {!current ? <main className="empty">{options && <p>This room has no options yet.{canEdit && ' Add one to start.'}</p>}</main> : (
        <div className="workspace">
          <aside className="left">
            <ProductPanel
              canReplace={unit?.label ?? null} locked={locked} onReplace={replaceUnit} onError={onError}
              onAdd={product => addUnit(middle => placeProduct(product, middle, placements, room.ceilingHeight))}
            />
            <section>
              <h2>Add a unit</h2>
              {locked && <p className="hint">{canEdit ? 'This option is locked. Copy it to try changes.' : 'You can look at this kitchen, but not change it.'}</p>}
              <ul className="catalogue">
                {catalogue.map(item => (
                  <li key={item.name}>
                    <span>{item.name}</span>
                    {item.widths.slice().sort((a, b) => a - b).map(w => (
                      <button key={w} disabled={locked} onClick={() => addUnit(middle => makePlacement(item, w, middle, placements, room.ceilingHeight))} aria-label={`Add ${item.name}, ${w} mm wide`}>{w}</button>
                    ))}
                  </li>
                ))}
              </ul>
            </section>
          </aside>

          <main>
            <div className="toolbar">
              {viewButtons.map(([from, name]) => <button key={from} onClick={() => view.current?.look(from)}>{name}</button>)}
              <label className="check"><input type="checkbox" checked={hideWallUnits} onChange={e => setHideWallUnits(e.target.checked)} />Hide wall units</label>
              <label>Compare with{' '}
                <select value={compared?.id ?? ''} onChange={e => setOther(e.target.value || null)}>
                  <option value="">nothing</option>
                  {options!.filter(o => o.id !== current.id).map(o => <option key={o.id} value={o.id}>{o.option.name}</option>)}
                </select>
              </label>
              <button onClick={() => attempt(view.current!.picture().then(p => p && download(p, `${fileName(current.option.name)}.png`)))}>Save picture</button>
            </div>
            <div className="views">
              <figure>
                <View3D ref={view} room={room} option={current.option} selected={selected} onSelect={setSelected} hideWallUnits={hideWallUnits} link={link} />
                {compared && <figcaption>{current.option.name}</figcaption>}
              </figure>
              {compared && (
                <figure>
                  <View3D room={room} option={compared.option} hideWallUnits={hideWallUnits} link={link} />
                  <figcaption>{compared.option.name}</figcaption>
                </figure>
              )}
            </div>
            {compared ? <Comparison room={room} options={[current.option, compared.option]} /> : (
              <PlanView
                room={room} placements={placements} selected={selected} problems={troubled} hideWallUnits={hideWallUnits} locked={locked}
                onSelect={setSelected}
                onMove={(i, to, merge) => {
                  change(current.id, o => ({ ...o, placements: o.placements.map((p, j) => (j === i ? to : p)) }), merge)
                  lastEdit.current = ''
                }}
              />
            )}
          </main>

          <aside className="right">
            {unit && (
              <UnitEditor
                unit={unit} locked={locked} onDelete={deleteUnit}
                onChange={to => setPlacements(ps => ps.map((p, i) => (i === selected ? to : p)), `unit ${selected}`)}
                onCopy={() => { setPlacements(ps => [...ps, { ...unit, x: unit.x + 100, y: unit.y + 100 }]); setSelected(placements.length) }}
              />
            )}
            <section>
              <h2>{problems.length ? `${problems.length} to check` : 'Everything fits'}</h2>
              <ul className="problems">
                {problems.map((p, i) => <li key={i}><button onClick={() => setSelected(p.placements.at(-1) ?? null)}>{p.message}</button></li>)}
              </ul>
            </section>
            <section>
              <h2>This option</h2>
              <p>{priceText(priceOf(placements))}</p>
              <fieldset disabled={locked}>
                <NameField key={current.id} value={current.option.name} onChange={name => edit(o => ({ ...o, name }), 'name')} />
                <label className="wide">Notes<textarea rows={3} value={current.option.notes}
                  onChange={e => edit(o => ({ ...o, notes: e.target.value }), 'notes')} /></label>
              </fieldset>
              {canEdit && <div className="buttons">
                <button onClick={() => attempt(copy(current.id).then(o => choose(o.id)))}>Copy option</button>
                <button onClick={() => attempt(setLocked(current.id, !locked))}>{locked ? 'Unlock' : 'Lock'}</button>
                <button disabled={locked} onClick={() => { undo(current.id); setSelected(null); lastEdit.current = '' }}>Undo</button>
                <button className="danger" disabled={locked} onClick={() => {
                  if (window.confirm(`Delete "${current.option.name}"? You can't undo this.`)) attempt(remove(current.id).then(() => choose('')))
                }}>Delete option</button>
              </div>}
            </section>
            <FinishesEditor option={current.option} locked={locked} onChange={f => edit(o => ({ ...o, finishes: f }), 'finishes')} />
          </aside>
        </div>
      )}
      </>}
    </>
  )
}

function Comparison({ room, options }: { room: StoredRoom['room']; options: DesignOption[] }) {
  const figures = options.map(o => figuresFor(room, o.placements))
  const rows: [string, (f: (typeof figures)[number]) => string][] = [
    ['Base cupboards and drawers', f => metres(f.baseStorage)],
    ['Wall cupboards', f => metres(f.wallStorage)],
    ['Tall cupboards', f => metres(f.tallStorage)],
    ['Clear worktop', f => `${f.worktop.toFixed(2)} m²`],
    ['Price of chosen products', f => money(f.price)],
    ['Units without a price', f => String(f.unpriced)],
    ['Things to check', f => String(f.problems)],
  ]
  return (
    <table className="comparison">
      <thead><tr><td />{options.map((o, i) => <th key={i} scope="col">{o.name}</th>)}</tr></thead>
      <tbody>
        {rows.map(([name, show]) => <tr key={name}><th scope="row">{name}</th>{figures.map((f, i) => <td key={i}>{show(f)}</td>)}</tr>)}
        <tr><th scope="row">Notes</th>{options.map((o, i) => <td key={i}>{o.notes || 'None'}</td>)}</tr>
      </tbody>
    </table>
  )
}

const priceText = ({ price, unpriced }: ReturnType<typeof priceOf>) =>
  `${money(price)} of products chosen. ${unpriced === 0 ? 'Everything has a price.' : `${unpriced} unit${unpriced === 1 ? '' : 's'} without a price.`}`

const LockIcon = () => (
  <svg className="lock" viewBox="0 0 12 14" role="img" aria-label="Locked">
    <path d="M3 6V4a3 3 0 0 1 6 0v2" fill="none" stroke="currentColor" strokeWidth="1.5" />
    <rect x="1" y="6" width="10" height="7" rx="1.5" fill="currentColor" />
  </svg>
)

const fileName = (name: string) => name.toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '') || 'kitchen'

function download(content: Blob, name: string) {
  const a = document.createElement('a')
  a.href = URL.createObjectURL(content)
  a.download = name
  a.click()
  setTimeout(() => URL.revokeObjectURL(a.href), 1000)
}
