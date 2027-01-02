import { useEffect } from 'react'
import { contactLink } from './pages'
import { useSite } from './session'

/** Anyone can read this, signed in or not. It has to be true on every site that runs this code. */
export function PrivacyPage() {
  const site = useSite()
  useEffect(() => { document.title = 'Privacy – Kitchen planner' }, [])
  if (!site) return null
  const { operator, contact, backups } = site
  const link = contact && contactLink(contact)
  return (
    <main className="welcome privacy">
      <h1>Kitchen planner</h1>
      <p className="lead">Privacy</p>
      <p>{operator ? `${operator} runs this site.` : 'To find out who runs this site, ask whoever sent your invitation.'}</p>

      <h2>What is kept</h2>
      <p>Your name and email address, when you were last here, and what you add: rooms, designs, products, notes and photos.</p>
      <p>What is typed under <strong>For</strong> when inviting someone is kept until the link is used or cancelled, or has expired.</p>

      <h2>Who can see it</h2>
      <p>The people in your group can see your name, your email address and everything in the group. Whoever you send an invitation to can see your name.</p>
      <p>
        The person who runs this site can see your name, your email address, when you were last here and how many groups you are in. They can
        also see each group's name, its owner, how many people are in it and the size of its notes. They could read the rest on its server.
      </p>

      <h2>Your login</h2>
      <p>Keycloak, the program that signs you in, keeps your login: your name, email address and password. Kitchen never sees the password you choose.</p>

      <h2>The iPhone scanner</h2>
      <p>
        A scan stays on your phone until you send it or share it. Sending it sends the room's name and measurements, with its doors and windows
        and where it found a sink. The app keeps and sends no pictures.
      </p>
      <p>
        You can also share the room or the raw scan as a file, with anyone you choose. The raw scan has the sizes and places of everything that
        was found in the room, such as furniture.
      </p>
      <p>
        The last scan stays on the phone until you scan again or delete the app. Your phone's own backups may have a copy. The app remembers your
        sign-in until you sign out, or until the sign-in ends by itself.
      </p>

      <h2>Pictures of products</h2>
      <p>A product's picture comes straight from the shop's site, so the shop can tell that someone looked at it.</p>

      <h2>Deleting it</h2>
      <p>If you own a group, you can delete it and everything in it, under <strong>People</strong>.</p>
      <p>
        To have your login, name and email address deleted, {contact
          ? <>write to {link ? <a href={link}>{contact}</a> : contact}.</> : 'ask whoever sent your invitation.'}
        {' '}If you own a group, first delete it or hand it to someone else. What you made in someone else's group stays there.
      </p>
      <p>{backups ? `Backups are kept for ${backups}, so what is deleted can stay in them for that long.`
        : 'Backups may keep a copy of what is deleted for a while.'}</p>

      <div className="buttons"><a className="button" href="/">Open the planner</a></div>
    </main>
  )
}
