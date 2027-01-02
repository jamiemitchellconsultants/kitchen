import { useState, type FormEvent } from 'react'
import type { Invitation, NewInvitation, PageOf, Role } from './api'
import { untilDay } from './people'
import { inviteLink, useList, useMoveFocus, type Listed, type OnError } from './session'

type InvitationsApi = {
  invitations: (after?: string) => Promise<PageOf<Invitation>>
  invite: (label: string, role: Role) => Promise<NewInvitation>
  cancelInvitation: (id: string) => Promise<void>
}

/** Makes links that let someone in, and lists those that wait to be used. */
export function Invitations({ api, title, example, asksRole = false, reloads = 0, onError }: {
  api: InvitationsApi
  title: string
  example: string
  /** Links to a group say what someone can do in it. Those that start a group don't. */
  asksRole?: boolean
  /** Change it when something else may have cancelled links. */
  reloads?: number
  onError: OnError
}) {
  const waiting = useList(api.invitations, onError, [api, reloads])
  const [label, setLabel] = useState('')
  const [role, setRole] = useState<Role>('view')
  const [made, setMade] = useState<NewInvitation | null>(null)
  const [busy, setBusy] = useState(false)
  const moveFocus = useMoveFocus()

  const invite = async (e: FormEvent) => {
    e.preventDefault()
    if (busy) return
    setBusy(true)
    try {
      const { token, ...invitation } = await api.invite(label.trim(), role)
      setMade({ token, ...invitation })
      waiting.change(all => [invitation, ...all])
      setLabel('')
    } catch (e) {
      onError(e as Error)
    } finally {
      setBusy(false)
    }
  }

  const cancel = async (id: string) => {
    try {
      await api.cancelInvitation(id)
      waiting.change(all => all.filter(i => i.id !== id))
      if (made?.id === id) setMade(null)
    } catch (e) {
      // Someone may have used it since.
      onError(e as Error)
      waiting.reload()
    }
    // The list goes with the last of them.
    moveFocus('invite')
  }

  return (
    <>
      <section>
        <h2 id="invite" tabIndex={-1}>{title}</h2>
        <form className="invite" onSubmit={invite}>
          <label>For <input maxLength={100} placeholder={example} value={label} onChange={e => setLabel(e.target.value)} /></label>
          {asksRole && (
            <fieldset>
              <legend>They can</legend>
              {(['edit', 'view'] as const).map(r => (
                <label key={r} className="check"><input type="radio" name="role" checked={role === r} onChange={() => setRole(r)} />{r}</label>
              ))}
            </fieldset>
          )}
          <button>Make a link</button>
        </form>
        {made && (
          <div className="once">
            <input key={made.id} readOnly autoFocus aria-label={`Invitation link${made.label && ` for ${made.label}`}`} aria-describedby="link-once"
              value={inviteLink(window.location.origin, made.token)} onFocus={e => e.target.select()} />
            <Copy key={made.token} text={inviteLink(window.location.origin, made.token)} />
            <span id="link-once">You won't see this link again. It works once, until {untilDay(made.expiresAt)}.</span>
          </div>
        )}
      </section>
      {waiting.items !== null && waiting.items.length > 0 && (
        <section>
          <h2>Waiting</h2>
          <ul className="waiting">
            {waiting.items.map(({ id, label, role, expiresAt }) => {
              const name = label ? `"${label}"` : 'A link with no name'
              return (
                <li key={id}>
                  <span>{name}, {role && `can ${role}, `}until {untilDay(expiresAt)}</span>
                  <button aria-label={`Cancel ${name}, until ${untilDay(expiresAt)}`} onClick={() => void cancel(id)}>Cancel</button>
                </li>
              )
            })}
          </ul>
          <ShowMore list={waiting} what="invitations" />
        </section>
      )}
    </>
  )
}

export function ShowMore({ list, what }: { list: Pick<Listed<unknown>, 'hasMore' | 'more'>; what: string }) {
  if (!list.hasMore) return null
  return <button className="more" aria-disabled={!list.more} aria-label={`Show more ${what}`} onClick={list.more}>Show more</button>
}

export function Copy({ text }: { text: string }) {
  const [result, setResult] = useState('')
  const copy = async () => {
    try {
      await navigator.clipboard.writeText(text)
      setResult('Copied.')
    } catch {
      setResult("Your browser didn't allow that. Select it and copy it yourself.")
    }
  }
  return <><button type="button" onClick={() => void copy()}>Copy</button><span role="status">{result}</span></>
}
