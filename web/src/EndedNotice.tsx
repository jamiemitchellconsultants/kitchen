import { signInAddress } from './pages'

/**
 * The session ended while they were here. Signing in opens another tab, because what they were doing stays on this one.
 * A room that the address asks for is opened there too.
 */
export function EndedNotice({ hash }: { hash: string }) {
  return (
    <div className="error" role="alert">
      You've been signed out. Sign in again, then carry on here. Your last change is still on this page.
      <a className="button" href={signInAddress(hash)} target="_blank">Sign in</a>
    </div>
  )
}
