import { useEffect, useState, type FormEvent, type ReactNode } from 'react'
import { accountApi, type Look, type Me } from './api'
import { inviteNext, inviteStep, openInvitation, type InviteNext } from './session'

const dead = {
  used: 'This link has been used. Ask for another.',
  expired: 'This link has expired. Ask for another.',
  cancelled: 'This link was cancelled. Ask for another.',
  unknown: "This link isn't one of ours. Check that you have all of it, or ask for another.",
}

/** What someone sees when they open a link. Looking uses nothing up: only the button does. */
export function InvitePage({ token, me, onLooked, onOpen, onAnotherAccount }: {
  token: string | null
  me: Me | null
  /** What the link turned out to be. */
  onLooked: (state: Look['state']) => void
  /** They are in the group, so show it. `accepted` is when the link got them in, and is done with. */
  onOpen: (groupId: string, accepted: boolean) => void
  onAnotherAccount: () => void
}) {
  /** null while it is being looked at. */
  const [opened, setOpened] = useState<InviteNext | null>(null)
  const [problem, setProblem] = useState<string | null>(null)
  const [accountGone, setAccountGone] = useState(false)
  const [looks, setLooks] = useState(0)
  const [busy, setBusy] = useState(false)
  const person = me?.id

  /** The app notices that they are signed out, and then this page is for someone who isn't signed in. */
  const isDone = (next: InviteNext) => {
    if (next.to === 'group') onOpen(next.groupId, true)
    if (next.to === 'signIn') setAccountGone(true)
    return next.to === 'group' || next.to === 'signIn'
  }

  useEffect(() => {
    let current = true
    setOpened(null)
    setProblem(null)
    void openInvitation(token, person).then(next => {
      if (!current || isDone(next)) return
      setOpened(next)
      if (next.to === 'show') onLooked(next.look.state)
    })
    return () => { current = false }
  }, [token, person, looks])

  const accept = async (groupName?: string) => {
    if (busy || opened?.to !== 'show') return
    setBusy(true)
    setProblem(null)
    const next = inviteNext(opened.look, true, await accountApi.accept(token!, person!, groupName).catch((e: Error) => e))
    if (next.to === 'group') return isDone(next)
    setBusy(false)
    if (isDone(next)) return
    if (next.to === 'lookAgain') setLooks(n => n + 1)
    if (next.to === 'say') setProblem(next.problem)
  }

  const page = (children: ReactNode) => (
    <main className="welcome">
      <h1>Kitchen planner</h1>
      {problem && <p className="problem" role="alert">{problem}</p>}
      {children}
      <p className="quiet"><a href="/privacy">Privacy</a></p>
    </main>
  )
  const who = me && <p className="who">You're signed in as {me.name || me.email}. <button onClick={onAnotherAccount}>Use another account</button></p>
  const elsewhere = !me ? <a className="button" href="/sign-in">Sign in</a>
    : (me.groups.length > 0 || me.admin) && <a className="button" href="/">Open the planner</a>

  if (!opened) return page(<p role="status">Opening your invitation…</p>)
  if (opened.to === 'say') return page(
    <>
      <p className="problem" role="alert">{opened.problem}</p>
      <button onClick={() => setLooks(n => n + 1)}>Try again</button>
    </>,
  )
  if (opened.to !== 'show') return page(
    <>
      <p className="lead">There's no invitation here. Open the link you were sent again.</p>
      <div className="buttons">{elsewhere}</div>
      {who}
    </>,
  )

  const { look } = opened
  const step = inviteStep(me, look)
  if (step === 'dead') {
    const mayBeTheirs = look.state === 'used' && !me
    return page(
      <>
        <p className="lead">{dead[look.state as keyof typeof dead]}</p>
        {mayBeTheirs && <p>If it was you who used it, sign in to open your group.</p>}
        <div className="buttons">{mayBeTheirs ? <a className="button" href="/sign-in?returnUrl=/invite">Sign in</a> : elsewhere}</div>
        {who}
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
      {step === 'member' && <div className="buttons"><button className="primary" onClick={() => onOpen(group!.id, false)}>Open "{group!.name}"</button></div>}
      {who}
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
