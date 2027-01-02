import { useEffect, useState, type FormEvent, type ReactNode } from 'react'
import { accountApi, ServerError, SignedOutError, type Look, type Me } from './api'
import { inviteStep } from './session'

const dead = {
  used: 'This link has been used. Ask for another.',
  expired: 'This link has expired. Ask for another.',
  cancelled: 'This link was cancelled. Ask for another.',
  unknown: "This link isn't one of ours. Check that you have all of it, or ask for another.",
}

/** What someone sees when they open a link. Looking uses nothing up: only the button does. */
export function InvitePage({ token, me, onOpen, onDead, onAnotherAccount }: {
  token: string | null
  me: Me | null
  /** They are in the group, so show it. */
  onOpen: (groupId: string) => void
  /** The link will never work again. */
  onDead: () => void
  onAnotherAccount: () => void
}) {
  const [look, setLook] = useState<Look | null>(null)
  const [problem, setProblem] = useState<string | null>(null)
  const [accountGone, setAccountGone] = useState(false)
  const [looks, setLooks] = useState(0)
  const [busy, setBusy] = useState(false)
  const person = me?.id

  useEffect(() => {
    let current = true
    const find = async (): Promise<Look | null> => {
      if (!token) return { state: 'unknown' }
      const found = await accountApi.look(token)
      if (found.state !== 'used' || !person) return found
      // It may be this person who used it. Only accepting can tell, and it gives them their group.
      try {
        const { group } = await accountApi.accept(token)
        if (current) onOpen(group.id)
        return null
      } catch (e) {
        if (e instanceof ServerError && e.status === 409) return found
        throw e
      }
    }
    setLook(null)
    setProblem(null)
    find().then(found => {
      if (!current) return
      setLook(found)
      // Someone signed out may have used it themselves, and comes back with it once they have signed in.
      if (found && found.state !== 'open' && (found.state !== 'used' || person)) onDead()
    }, (e: Error) => { if (current && !(e instanceof SignedOutError)) setProblem(e.message) })
    return () => { current = false }
  }, [token, person, looks])

  const accept = async (groupName?: string) => {
    if (busy) return
    setBusy(true)
    setProblem(null)
    try {
      onOpen((await accountApi.accept(token!, groupName)).group.id)
    } catch (e) {
      setBusy(false)
      if (e instanceof SignedOutError) setAccountGone(true)
      // It stopped working since they opened the page. Looking again says why.
      else if (e instanceof ServerError && [404, 409].includes(e.status)) setLooks(n => n + 1)
      else setProblem((e as Error).message)
    }
  }

  const page = (children: ReactNode) => (
    <main className="welcome">
      <h1>Kitchen planner</h1>
      {problem && <p className="problem" role="alert">{problem}</p>}
      {children}
    </main>
  )
  if (!look) return page(problem ? <button onClick={() => setLooks(n => n + 1)}>Try again</button> : <p role="status">Opening your invitation…</p>)

  const step = inviteStep(me, look)
  if (step === 'dead') {
    const wasUsed = look.state === 'used' && !me
    return page(
      <>
        <p className="lead">{dead[look.state as keyof typeof dead]}</p>
        {wasUsed && <p>If it was you who used it, sign in to open your group.</p>}
        <div className="buttons">
          {me ? <a className="button" href="/">Open the planner</a> : <a className="button" href={wasUsed ? '/sign-in?returnUrl=/invite' : '/sign-in'}>Sign in</a>}
        </div>
      </>,
    )
  }

  const { group, role, invitedBy } = look
  return page(
    <>
      <p className="lead">{invitedBy} invited you to {group ? `"${group.name}"` : 'plan your kitchen'}.</p>
      {step === 'member' ? <p>You're already in this group, so the link is still unused.</p> : (
        <p>{!group ? "You'll have a group of your own, and can invite others to it."
          : role === 'view' ? "You'll be able to look at everything in it, but not change it."
          : "You'll be able to look at everything in it, and change it."}</p>
      )}
      {step === 'signIn' && (
        <>
          {accountGone && <p className="problem" role="alert">You're not signed in any more. Sign in again. If that doesn't work, create your account again.</p>}
          <div className="buttons">
            <a className="button primary" href="/sign-in?create=true&returnUrl=/invite">Create an account</a>
            <a className="button" href="/sign-in?returnUrl=/invite">I have an account</a>
          </div>
        </>
      )}
      {step === 'nameGroup' && <NameGroup busy={busy} onName={name => void accept(name)} />}
      {step === 'join' && <div className="buttons"><button className="primary" aria-disabled={busy} onClick={() => void accept()}>Join "{group!.name}"</button></div>}
      {step === 'member' && <div className="buttons"><button className="primary" onClick={() => onOpen(group!.id)}>Open "{group!.name}"</button></div>}
      {me && <p className="who">You're signed in as {me.name || me.email}. <button onClick={onAnotherAccount}>Use another account</button></p>}
      <p className="quiet">
        Your designs, notes and photos are seen only by people in your group. The person who runs this site could read them on its server.
      </p>
    </>,
  )
}

function NameGroup({ busy, onName }: { busy: boolean; onName: (name: string) => void }) {
  const [name, setName] = useState('')
  const start = (e: FormEvent) => { e.preventDefault(); onName(name.trim()) }
  return (
    <form onSubmit={start}>
      <label className="wide">Your group's name
        <input required maxLength={100} pattern=".*\S.*" placeholder="Smith family" value={name} onChange={e => setName(e.target.value)} />
      </label>
      <div className="buttons"><button className="primary" aria-disabled={busy}>Start the group</button></div>
    </form>
  )
}
