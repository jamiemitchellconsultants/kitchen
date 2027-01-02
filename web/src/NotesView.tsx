import { useEffect, useState } from 'react'
import Markdown from 'react-markdown'
import remarkGfm from 'remark-gfm'
import { addressOf, bySection, linkTo, type Note } from './notes'
import { noteAddress } from './pages'
import { useGroup } from './session'

const day = (date: string) => new Date(date).toLocaleDateString('en-GB', { day: 'numeric', month: 'long', year: 'numeric' })

/** An index of the notes, drawings and photos kept with the kitchen, and the one chosen from it. */
export default function NotesView({ chosen, onError }: { chosen: string | null; onError: (e: string) => void }) {
  const { api } = useGroup()
  const [notes, setNotes] = useState<Note[] | null>(null)
  useEffect(() => { api.notes().then(setNotes, e => onError(e.message)) }, [api, onError])

  if (!notes) return <main className="empty" />
  if (!notes.length) return <main className="empty"><p>There are no notes yet.</p></main>
  const found = bySection(notes)
  const note = chosen ? notes.find(n => n.name === chosen) : found[0].notes[0]
  return (
    <div className="notes">
      <nav className="index" aria-label="Notes">
        {found.map(section => (
          <section key={section.title}>
            <h2>{section.title}</h2>
            <ul>
              {section.notes.map(n => (
                <li key={n.name}>
                  <a href={noteAddress(n.name)} aria-current={n === note ? 'page' : undefined}>
                    {n.title}{n.outOfDate && <span className="old">Out of date</span>}
                  </a>
                </li>
              ))}
            </ul>
          </section>
        ))}
      </nav>
      <main key={note?.name}>
        {note ? <Viewer note={note} notes={notes} onError={onError} /> : <p>That note isn't here any more. Choose another from the list.</p>}
      </main>
    </div>
  )
}

function Viewer({ note, notes, onError }: { note: Note; notes: Note[]; onError: (e: string) => void }) {
  const address = addressOf(useGroup().id, note), end = note.name.split('.').at(-1)
  return (
    <article>
      <p className="about">
        {note.title}, updated {day(note.updatedAt)}. <a href={address} target="_blank" rel="noreferrer">Open the file</a>
      </p>
      {note.outOfDate && <p className="warning">This is out of date. It shows the kitchen before later corrections.</p>}
      {end === 'md' ? <Page address={address} notes={notes} onError={onError} />
        : end === 'pdf' ? <iframe title={note.title} src={address} />
        : end === 'json' ? (
          <>
            <p>This is a kitchen file, which can be brought back as a separate room. Download it, then choose <b>Import</b> in the planner.</p>
            <a className="button" href={address} download={note.name.replace(/json$/, 'kitchen.json')}>Download</a>
          </>
        ) : <a href={address} target="_blank" rel="noreferrer"><img src={address} alt={note.title} /></a>}
    </article>
  )
}

function Page({ address, notes, onError }: { address: string; notes: Note[]; onError: (e: string) => void }) {
  const [text, setText] = useState('')
  useEffect(() => {
    let current = true
    fetch(address).then(r => { if (!r.ok) throw new Error("That note couldn't be read."); return r.text() })
      .then(t => { if (current) setText(t) }, e => onError(e.message))
    return () => { current = false }
  }, [address, onError])
  return (
    <div className="page">
      <Markdown remarkPlugins={[remarkGfm]} components={{
        a: ({ href, children }) => <a {...linkTo(href, notes)}>{children}</a>,
        table: ({ children }) => <div className="table"><table>{children}</table></div>,
      }}>{text}</Markdown>
    </div>
  )
}
