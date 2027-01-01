import { lazy, Suspense, useCallback, useEffect, useMemo, useRef, useState, useSyncExternalStore } from 'react'
import { api } from './api'
import { catalogue, makePlacement } from './catalogue'
import { figuresFor, findProblems, priceOf } from './checks'
import { FinishesEditor, NameField, UnitEditor } from './Inspector'
import { isInset, type DesignOption, type KitchenFile, type Placement, type Product, type StoredRoom } from './model'
import { noteAddress, noteInAddress } from './notes'
import { PlanView } from './PlanView'
import { ProductPanel } from './ProductPanel'
import { money, placeProduct, replaceWith } from './products'
import { useOptions } from './useOptions'
import { CameraLink, View3D, type View3DHandle, type Viewpoint } from './View3D'

/** Loaded when first opened, as reading formatted text takes a lot of code. */
const NotesView = lazy(() => import('./NotesView'))

const watchAddress = (changed: () => void) => {
  window.addEventListener('hashchange', changed)
  return () => window.removeEventListener('hashchange', changed)
}

const metres = (mm: number) => `${(mm / 1000).toFixed(1)} m`

export function App() {
  const [rooms, setRooms] = useState<StoredRoom[] | null>(null)
  const [roomId, setRoomId] = useState<string | null>(() => localStorage.getItem('room'))
  const [error, setError] = useState<string | null>(null)
  const room = rooms?.find(r => r.id === roomId) ?? null

  useEffect(() => {
    api.rooms().then(found => {
      setRooms(found)
      setRoomId(id => (found.some(r => r.id === id) ? id : found[0]?.id ?? null))
    }, e => setError(e.message))
  }, [])
  useEffect(() => { if (roomId) localStorage.setItem('room', roomId) }, [roomId])

  const importFile = async (file: File) => {
    try {
      const kitchen = JSON.parse(await file.text()) as KitchenFile
      if (!kitchen.room || !Array.isArray(kitchen.options)) throw new Error("That isn't a kitchen file.")
      const saved = await api.addRoom(kitchen.room)
      try {
        for (const option of kitchen.options) await api.addOption(saved.id, option)
      } catch (e) {
        await api.deleteRoom(saved.id)
        throw e
      }
      setRooms(r => [saved, ...(r ?? [])])
      setRoomId(saved.id)
      setError(null)
    } catch (e) {
      setError(`${file.name} couldn't be imported. ${(e as Error).message}`)
    }
  }
  const importButton = (
    <label className="button">
      Import
      <input type="file" accept=".json" onChange={e => {
        const file = e.target.files?.[0]
        if (file) void importFile(file)
        e.target.value = ''
      }} />
    </label>
  )

  return (
    <div className="app">
      {error && <div className="error" role="alert">{error}<button onClick={() => setError(null)}>Dismiss</button></div>}
      {room ? (
        <Planner key={room.id} stored={room} onError={setError}>
          <select aria-label="Room" value={room.id} onChange={e => setRoomId(e.target.value)}>
            {rooms!.map(r => <option key={r.id} value={r.id}>{r.room.name}</option>)}
          </select>
          {importButton}
        </Planner>
      ) : rooms && (
        <main className="empty">
          <h1>No rooms yet</h1>
          <p>Send a scan from your phone and reload this page, or import a kitchen file.</p>
          {importButton}
        </main>
      )}
    </div>
  )
}

function Planner({ stored, onError, children }: { stored: StoredRoom; onError: (e: string) => void; children: React.ReactNode }) {
  const { room } = stored
  const { options, unsaved, change, undo, add, copy, setLocked, remove } = useOptions(stored.id, onError)
  const [chosen, setChosen] = useState<string | null>(null)
  const [other, setOther] = useState<string | null>(null)
  const [selected, setSelected] = useState<number | null>(null)
  const [hideWallUnits, setHideWallUnits] = useState(false)
  const [link] = useState(() => new CameraLink())
  const view = useRef<View3DHandle>(null)
  const note = noteInAddress(useSyncExternalStore(watchAddress, () => window.location.hash))
  const reading = note !== undefined
  const lastEdit = useRef('')

  const current = options?.find(o => o.id === chosen) ?? options?.[0] ?? null
  const compared = options?.find(o => o.id === other && o.id !== current?.id) ?? null
  const locked = current?.option.locked ?? false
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
  const attempt = (work: Promise<unknown>) => void work.catch((e: Error) => onError(e.message))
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
      if (reading) return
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
      <header>
        <h1>Kitchen planner</h1>
        {children}
        <button onClick={exportFile} disabled={!options}>Export</button>
        <a className="button" href={reading ? '#' : noteAddress()}>{reading ? 'Back to the plan' : 'Notes'}</a>
        <span className="status" role="status">{unsaved ? 'Saving…' : 'Saved'}</span>
      </header>
      {reading ? <Suspense fallback={<main className="empty" />}><NotesView chosen={note} onError={onError} /></Suspense> : <>
      <nav aria-label="Options">
        {options?.map(o => (
          <button key={o.id} className="tab" aria-current={o.id === current?.id} onClick={() => choose(o.id)}>
            {o.option.locked && <LockIcon />}{o.option.name}
          </button>
        ))}
        <button onClick={newOption}>New option</button>
      </nav>

      {!current ? <main className="empty">{options && <p>This room has no options yet. Add one to start.</p>}</main> : (
        <div className="workspace">
          <aside className="left">
            <ProductPanel
              canReplace={unit?.label ?? null} locked={locked} onReplace={replaceUnit} onError={onError}
              onAdd={product => addUnit(middle => placeProduct(product, middle, placements, room.ceilingHeight))}
            />
            <section>
              <h2>Add a unit</h2>
              {locked && <p className="hint">This option is locked. Copy it to try changes.</p>}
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
                {problems.map((p, i) => <li key={i}><button onClick={() => setSelected(p.placements.at(-1)!)}>{p.message}</button></li>)}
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
              <div className="buttons">
                <button onClick={() => attempt(copy(current.id).then(o => choose(o.id)))}>Copy option</button>
                <button onClick={() => attempt(setLocked(current.id, !locked))}>{locked ? 'Unlock' : 'Lock'}</button>
                <button disabled={locked} onClick={() => { undo(current.id); setSelected(null); lastEdit.current = '' }}>Undo</button>
                <button className="danger" disabled={locked} onClick={() => {
                  if (window.confirm(`Delete "${current.option.name}"? You can't undo this.`)) attempt(remove(current.id).then(() => choose('')))
                }}>Delete option</button>
              </div>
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
