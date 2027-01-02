import { Fragment, useRef, useState } from 'react'
import { adminApi, ServerError, type KnownGroup, type KnownPerson } from './api'
import { Copy, Invitations, ShowMore } from './Invitations'
import { groups as countGroups, lastHere, megabytes, people as countPeople, standing } from './people'
import { useList, useSession, type OnError } from './session'

/** Who uses this site and what they have, without what is in it. */
export function AdminView({ onError }: { onError: OnError }) {
  const { me, refresh } = useSession()
  const people = useList(adminApi.people, onError, [])
  const groups = useList(adminApi.groups, onError, [])
  // Only ever here, so it is gone once they leave the page or press Done.
  const [password, setPassword] = useState<{ id: string; text: string } | null>(null)
  const [done, setDone] = useState('')
  const [changes, setChanges] = useState(0)
  const busy = useRef(false)

  const attempt = async (work: () => Promise<string>) => {
    if (busy.current) return
    busy.current = true
    setDone('')
    try {
      setDone(await work())
    } catch (e) {
      onError(e as Error)
      if (e instanceof ServerError && [404, 409].includes(e.status)) {
        people.reload()
        groups.reload()
        await refresh()
      }
    } finally {
      busy.current = false
    }
  }

  const show = (person: KnownPerson) => {
    people.change(all => all.map(p => (p.id === person.id ? person : p)))
    // Whether a group can be handed on goes by its owner, and deactivating someone cancels the links they made.
    groups.reload()
    setChanges(n => n + 1)
  }

  const deactivate = (person: KnownPerson) => {
    if (!person.deactivated && !window.confirm(
      `Deactivate ${person.name}? They'll be signed out everywhere, and links they made will stop working. Their groups stay, and you can reactivate them.`)) return
    void attempt(async () => {
      const now = await adminApi.deactivate(person.id)
      show(now)
      if (password?.id === person.id) setPassword(null)
      return now.keycloakPending ? '' : `${person.name} is deactivated.`
    })
  }

  const reactivate = (person: KnownPerson) => attempt(async () => {
    const now = await adminApi.reactivate(person.id)
    show(now)
    return now.deactivated ? `${person.name} is still deactivated.` : `${person.name} can sign in again.`
  })

  const newPassword = (person: KnownPerson) => {
    if (!window.confirm(`Give ${person.name} a new password? The old one will stop working, and they'll be signed out everywhere.`)) return
    void attempt(async () => {
      setPassword(null)
      setPassword({ id: person.id, text: (await adminApi.newPassword(person.id)).password })
      return ''
    })
  }

  const handOn = (group: KnownGroup, to: { id: string; name: string }) => {
    if (!window.confirm(`Hand "${group.name}" over to ${to.name}? They'll be its owner.`)) return
    void attempt(async () => {
      await adminApi.handOn(group.id, to.id)
      groups.reload()
      return `${to.name} owns "${group.name}" now.`
    })
  }

  return (
    <main className="people">
      <Invitations api={adminApi} title="Invite a household" example="The Joneses" reloads={changes} onError={onError} />

      <section>
        <h2>People</h2>
        <p className="done" role="status">{done}</p>
        <div className="table">
          <table>
            <thead><tr>
              <th scope="col">Name</th><th scope="col">Email</th><th scope="col">In</th><th scope="col">Last here</th><th scope="col"><span className="unseen">Change</span></th>
            </tr></thead>
            <tbody>
              {people.items?.map(p => (
                <Fragment key={p.id}>
                  <tr>
                    <th scope="row">{p.name}{p.id === me.id && <span className="quiet"> (you)</span>}</th>
                    <td>{p.email}</td>
                    <td>{countGroups(p.groups)}</td>
                    <td>{lastHere(p.lastSeenAt)}</td>
                    <td>
                      {standing(p) && <p className="warning">{standing(p)}</p>}
                      {/* Nobody can shut themselves out, or needs a password from themselves. */}
                      {p.id !== me.id && <div className="buttons">
                        {(!p.deactivated || p.keycloakPending) && <button className="danger" aria-label={`Deactivate ${p.name}`} onClick={() => deactivate(p)}>Deactivate</button>}
                        {p.deactivated ? <button aria-label={`Reactivate ${p.name}`} onClick={() => void reactivate(p)}>Reactivate</button>
                          : <button aria-label={`New password for ${p.name}`} onClick={() => newPassword(p)}>New password</button>}
                      </div>}
                    </td>
                  </tr>
                  {password?.id === p.id && (
                    <tr>
                      <td colSpan={5}>
                        <div className="once">
                          <input key={password.text} className="password" readOnly autoFocus autoComplete="off" aria-label={`Temporary password for ${p.name}`}
                            aria-describedby="password-once" value={password.text} onFocus={e => e.target.select()} />
                          <Copy key={`copy ${password.text}`} text={password.text} />
                          <span id="password-once">You won't see this password again. {p.name} must change it when they sign in.</span>
                          <button onClick={() => setPassword(null)}>Done</button>
                        </div>
                      </td>
                    </tr>
                  )}
                </Fragment>
              ))}
            </tbody>
          </table>
        </div>
        <ShowMore list={people} what="people" />
      </section>

      <section>
        <h2>Groups</h2>
        <div className="table">
          <table>
            <thead><tr>
              <th scope="col">Name</th><th scope="col">Owner</th><th scope="col">People</th><th scope="col">Notes</th><th scope="col"><span className="unseen">Change</span></th>
            </tr></thead>
            <tbody>
              {groups.items?.map(g => (
                <tr key={g.id}>
                  <th scope="row">{g.name}</th>
                  <td>{g.owner ?? 'No owner'}{g.ownerDeactivated && <span className="quiet"> (deactivated)</span>}</td>
                  <td>{countPeople(g.people)}</td>
                  <td>{megabytes(g.bytes)}</td>
                  <td>{g.ownerDeactivated && <HandOn group={g} onHandOn={handOn} />}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
        <ShowMore list={groups} what="groups" />
      </section>
    </main>
  )
}

function HandOn({ group, onHandOn }: { group: KnownGroup; onHandOn: (group: KnownGroup, to: { id: string; name: string }) => void }) {
  const { editors = [] } = group
  const [id, setId] = useState('')
  const chosen = editors.find(e => e.id === id) ?? editors[0]
  if (!chosen) return <span className="quiet">Nobody else can edit it.</span>
  return (
    <div className="buttons">
      <select aria-label={`New owner for ${group.name}`} value={chosen.id} onChange={e => setId(e.target.value)}>
        {editors.map(e => <option key={e.id} value={e.id}>{e.name}</option>)}
      </select>
      <button aria-label={`Hand ${group.name} over to ${chosen.name}`} onClick={() => onHandOn(group, chosen)}>Hand over</button>
    </div>
  )
}
