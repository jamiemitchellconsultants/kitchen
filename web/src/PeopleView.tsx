import { useRef, useState, type FormEvent } from 'react'
import { ServerError, type Member, type Role } from './api'
import { Invitations, ShowMore } from './Invitations'
import { roleNames } from './people'
import { useGroup, useList, useMoveFocus, useSession, useSite, type OnError } from './session'

/** Where to get the iPhone app, if the site has somewhere. */
export function GetScanner() {
  const link = useSite()?.scannerLink
  return link && (
    <div className="scanner">
      <a className="button" href={link} target="_blank" rel="noreferrer">Get the iPhone scanner</a>
      <span className="quiet">You need an iPhone Pro.</span>
    </div>
  )
}

/** Who is in the group and what they can do, and links for others to join it. */
export function PeopleView({ onError }: { onError: OnError }) {
  const { id: groupId, name: groupName, role: mine, canEdit, api } = useGroup()
  const { me, saving, refresh } = useSession()
  const members = useList(api.members, onError, [api])
  const [open, setOpen] = useState<'rename' | 'delete' | null>(null)
  const [done, setDone] = useState('')
  const [changes, setChanges] = useState(0)
  const busy = useRef(false)
  const title = useRef<HTMLHeadingElement>(null)
  const moveFocus = useMoveFocus()
  const owns = mine === 'owner'

  /** Back to the button that opened the form. */
  const close = (button: 'rename' | 'delete') => {
    setOpen(null)
    moveFocus(button)
  }

  /** Does one thing at a time. If it is refused, what is on the page is probably out of date. */
  const attempt = async (work: () => Promise<unknown>, said = '') => {
    if (busy.current) return
    busy.current = true
    setDone('')
    try {
      await work()
      setDone(said)
    } catch (e) {
      onError(e as Error)
      if (e instanceof ServerError && e.status < 500 && e.status !== 400) {
        members.reload()
        await refresh()
      }
    } finally {
      busy.current = false
    }
  }

  // Changing or removing someone cancels the links they made.
  const changeRole = (member: Member, role: Role) => attempt(async () => {
    await api.changeRole(member.id, role)
    members.change(all => all.map(m => (m.id === member.id ? { ...m, role } : m)))
    setChanges(n => n + 1)
  }, `${member.name} can now ${role}.`)

  const remove = (member: Member) => {
    if (!window.confirm(`Remove ${member.name} from "${groupName}"? They'll need another invitation to come back.`)) return
    void attempt(async () => {
      await api.removeMember(member.id)
      members.change(all => all.filter(m => m.id !== member.id))
      setChanges(n => n + 1)
      title.current?.focus()
    }, `${member.name} was removed.`)
  }

  const handOver = (member: Member) => {
    if (!window.confirm(`Hand "${groupName}" over to ${member.name}? They'll be its owner, and you'll still be able to edit.`)) return
    void attempt(async () => {
      await api.changeRole(member.id, 'owner')
      members.reload()
      await refresh()
      title.current?.focus()
    }, `${member.name} is the owner now.`)
  }

  /** Goes back to the plan, of another group if they have one. */
  const goneFrom = async () => {
    saving.forget(groupId)
    // First, or the plan would ask for what is no longer theirs.
    await refresh()
    window.location.hash = ''
  }

  const leave = () => {
    if (!window.confirm(`Leave "${groupName}"? You'll need another invitation to come back.`)) return
    void attempt(async () => {
      const question = await saving.lossBefore('Leave', groupId)
      if (question && !window.confirm(question)) return
      await api.removeMember(me.id)
      await goneFrom()
    })
  }

  const rename = (name: string) => attempt(async () => {
    await api.rename(name)
    await refresh()
    setOpen(null)
    title.current?.focus()
  }, 'Renamed.')

  const deleteGroup = () => attempt(async () => {
    await saving.sendAll()
    await api.deleteGroup()
    await goneFrom()
  })

  return (
    <main className="people">
      <section>
        <div className="title">
          <h2 ref={title} tabIndex={-1}>{groupName}</h2>
          {owns && open !== 'rename' && <button id="rename" onClick={() => setOpen('rename')}>Rename</button>}
        </div>
        {open === 'rename' && <Rename name={groupName} onSave={rename} onCancel={() => close('rename')} />}
        <p className="done" role="status">{done}</p>
        <div className="table">
          <table>
            <thead><tr><th scope="col">Name</th><th scope="col">Email</th><th scope="col">They can</th><th scope="col"><span className="unseen">Change</span></th></tr></thead>
            <tbody>
              {members.items?.map(m => (
                <tr key={m.id}>
                  <th scope="row">{m.name}{m.id === me.id && <span className="quiet"> (you)</span>}</th>
                  <td>{m.email}</td>
                  <td>
                    {owns && m.role !== 'owner' ? (
                      <select aria-label={`What ${m.name} can do`} value={m.role} onChange={e => void changeRole(m, e.target.value as Role)}>
                        {(['edit', 'view'] as const).map(r => <option key={r} value={r}>{roleNames[r]}</option>)}
                      </select>
                    ) : roleNames[m.role]}
                  </td>
                  <td>
                    {owns && m.role !== 'owner' && <div className="buttons">
                      {m.role === 'edit' && <button aria-label={`Hand the group over to ${m.name}`} onClick={() => handOver(m)}>Hand over</button>}
                      <button className="danger" aria-label={`Remove ${m.name}`} onClick={() => remove(m)}>Remove</button>
                    </div>}
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
        <ShowMore list={members} what="people" />
      </section>

      {canEdit && <Invitations key={groupId} api={api} title="Invite someone" example="Kitchen fitter" asksRole reloads={changes} onError={onError} />}
      {canEdit && <GetScanner />}

      <section>
        {!owns ? <button className="danger" onClick={leave}>Leave this group</button>
          : open === 'delete' ? <DeleteGroup name={groupName} onDelete={deleteGroup} onCancel={() => close('delete')} />
          : <>
            <p className="hint">To leave, first hand the group over to someone who can edit.</p>
            <button id="delete" className="danger" onClick={() => setOpen('delete')}>Delete group</button>
          </>}
      </section>
    </main>
  )
}

function Rename({ name, onSave, onCancel }: { name: string; onSave: (name: string) => void; onCancel: () => void }) {
  const [text, setText] = useState(name)
  const save = (e: FormEvent) => { e.preventDefault(); onSave(text.trim()) }
  return (
    <form className="invite" onSubmit={save}>
      <label>Name <input autoFocus required maxLength={100} pattern=".*\S.*" value={text} onChange={e => setText(e.target.value)} /></label>
      <button className="primary">Save</button>
      <button type="button" onClick={onCancel}>Cancel</button>
    </form>
  )
}

function DeleteGroup({ name, onDelete, onCancel }: { name: string; onDelete: () => void; onCancel: () => void }) {
  const [text, setText] = useState('')
  const matches = text.trim() === name.trim()
  return (
    <form className="sure" onSubmit={e => { e.preventDefault(); if (matches) onDelete() }}>
      <p id="delete-warning">Delete "{name}" and everything in it? You can't undo this. Backups may keep a copy for a while.</p>
      <label className="wide">Type the group's name to delete it
        <input autoFocus autoComplete="off" aria-describedby="delete-warning" value={text} onChange={e => setText(e.target.value)} />
      </label>
      <div className="buttons">
        <button className="danger" disabled={!matches}>Delete group</button>
        <button type="button" onClick={onCancel}>Cancel</button>
      </div>
    </form>
  )
}
