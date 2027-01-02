import { useEffect, useState, type FormEvent } from 'react'
import { catalogue } from './catalogue'
import type { Product, ProductDetails, StoredProduct } from './model'
import { guessItem, itemFor, missing, money, shopOf } from './products'
import { useGroup } from './session'

type Draft = { id?: string; note: string; found: ProductDetails; type: string }

export function ProductPanel({ canReplace, locked, onAdd, onReplace, onError }: {
  /** The name of the selected unit, if there is one to replace. */
  canReplace: string | null
  /** The list can still be changed while the option is locked, but not the option. */
  locked: boolean
  onAdd: (product: Product) => void
  onReplace: (product: Product) => void
  onError: (message: string) => void
}) {
  const { api, canEdit } = useGroup()
  const [products, setProducts] = useState<StoredProduct[]>([])
  const [link, setLink] = useState('')
  const [reading, setReading] = useState(false)
  const [draft, setDraft] = useState<Draft | null>(null)

  useEffect(() => { api.products().then(setProducts, (e: Error) => onError(e.message)) }, [api, onError])

  const read = async (e: FormEvent) => {
    e.preventDefault()
    const url = link.trim()
    if (!url) return
    setReading(true)
    try {
      const found = await api.readProduct({ url })
      setDraft({ found, type: guessItem(found.name ?? '')?.name ?? '', note: describe(found) })
    } catch (e) {
      setDraft({
        found: { url: shopOf(url) ? url : undefined }, type: '',
        note: `${(e as Error).message} Fill this in yourself, or paste the page's text below.`,
      })
    } finally {
      setReading(false)
    }
  }

  const save = async (product: Product) => {
    try {
      const saved = draft?.id ? await api.saveProduct(draft.id, product) : await api.addProduct(product)
      setProducts(ps => (draft?.id ? ps.map(p => (p.id === saved.id ? saved : p)) : [saved, ...ps]))
      setDraft(null)
      setLink('')
    } catch (e) {
      onError((e as Error).message)
    }
  }

  const remove = async ({ id, product }: StoredProduct) => {
    if (!window.confirm(`Remove "${product.name}" from your products? Designs that use it keep it.`)) return
    try {
      await api.deleteProduct(id)
      setProducts(ps => ps.filter(p => p.id !== id))
    } catch (e) {
      onError((e as Error).message)
    }
  }

  return (
    <section>
      <h2>Your products</h2>
      {canEdit && (
        <form className="link" onSubmit={read}>
          <input type="url" aria-label="Link to a product" placeholder="Paste a product link" value={link} onChange={e => setLink(e.target.value)} />
          <button disabled={reading || !link.trim()}>{reading ? 'Reading…' : 'Read'}</button>
        </form>
      )}
      {canEdit && draft && <ProductForm key={draft.id ?? draft.note} draft={draft} onSave={save} onCancel={() => setDraft(null)} />}
      {!draft && products.length === 0 && (
        <p className="quiet">{canEdit ? "Paste a link from a shop's website to use the real thing, with its size and price." : 'There are no products yet.'}</p>
      )}
      <ul className="products">
        {products.map(stored => {
          const { product: p } = stored
          return (
            <li key={stored.id}>
              {p.image && <img src={p.image} alt="" loading="lazy" referrerPolicy="no-referrer" onError={e => { e.currentTarget.hidden = true }} />}
              <div>
                <strong>{p.name}</strong>
                <span className="quiet">
                  {p.price === undefined ? 'No price' : money(p.price)} · {p.width} × {p.depth} × {p.height}
                  {p.url && <> · <a href={p.url} target="_blank" rel="noreferrer">{shopOf(p.url)}</a></>}
                </span>
                {canEdit && <span className="buttons">
                  <button disabled={locked} onClick={() => onAdd(p)}>Add</button>
                  <button disabled={locked || !canReplace} title={locked ? 'This option is locked' : canReplace ? `Put this in place of ${canReplace}` : 'Select a unit first'} onClick={() => onReplace(p)}>Replace selected</button>
                  <button onClick={() => setDraft({ id: stored.id, found: p, type: itemFor(p)?.name ?? '', note: '' })}>Edit</button>
                  <button className="danger" onClick={() => void remove(stored)}>Remove</button>
                </span>}
              </div>
            </li>
          )
        })}
      </ul>
    </section>
  )
}

function describe(found: ProductDetails): string {
  const gaps = missing(found)
  return gaps.length === 0 ? 'Check these against the page, then save.'
    : `Couldn't find the ${new Intl.ListFormat('en-GB').format(gaps)}. Check the rest against the page.`
}

const sizes = [['width', 'Width'], ['depth', 'Depth'], ['height', 'Height']] as const

function ProductForm({ draft, onSave, onCancel }: { draft: Draft; onSave: (p: Product) => void; onCancel: () => void }) {
  const { api } = useGroup()
  const text = (value?: string | number) => (value === undefined ? '' : String(value))
  const [note, setNote] = useState(draft.note)
  const [type, setType] = useState(draft.type)
  const [fields, setFields] = useState({
    name: text(draft.found.name), price: text(draft.found.price), url: text(draft.found.url),
    width: text(draft.found.width), depth: text(draft.found.depth), height: text(draft.found.height),
  })
  const set = (key: keyof typeof fields) => (e: { target: { value: string } }) => {
    const { value } = e.target
    setFields(f => ({ ...f, [key]: value }))
    if (key === 'name' && !type) setType(guessItem(value)?.name ?? '')
  }

  const readText = async (pasted: string) => {
    if (!pasted.trim()) return
    try {
      const found = await api.readProduct({ text: pasted })
      const next = { ...fields }
      for (const key of ['price', 'width', 'depth', 'height'] as const) if (!next[key]) next[key] = text(found[key])
      setFields(next)
      const gaps = (['name', 'width', 'depth', 'height', 'price'] as const).filter(k => !next[k].trim())
      setNote(gaps.length ? `Still needed: ${gaps.join(', ')}.` : 'Check these against the page, then save.')
    } catch (e) {
      setNote((e as Error).message)
    }
  }

  const submit = (e: FormEvent) => {
    e.preventDefault()
    const item = catalogue.find(i => i.name === type)!
    onSave({
      name: fields.name.trim(), kind: item.kind, model: item.model,
      width: Number(fields.width), depth: Number(fields.depth), height: Number(fields.height),
      price: fields.price === '' ? undefined : Number(fields.price), url: fields.url.trim() || undefined, image: draft.found.image,
    })
  }

  return (
    <form className="product" onSubmit={submit}>
      {note && <p role="status">{note}</p>}
      <label className="wide">Name<input required maxLength={200} pattern=".*\S.*" value={fields.name} onChange={set('name')} /></label>
      <label className="wide">Type
        <select required value={type} onChange={e => setType(e.target.value)}>
          <option value="">Choose one</option>
          {catalogue.map(i => <option key={i.name}>{i.name}</option>)}
        </select>
      </label>
      <div className="fields">
        {sizes.map(([key, label]) => (
          <label key={key}>{label}, mm<input required type="number" min={1} max={10000} value={fields[key]} onChange={set(key)} /></label>
        ))}
        <label>Price, £<input type="number" min={0} max={1000000} step="0.01" value={fields.price} onChange={set('price')} /></label>
      </div>
      <label className="wide">Link<input type="url" value={fields.url} onChange={set('url')} /></label>
      {!draft.id && (
        <label className="wide">Page text
          <textarea rows={2} placeholder="Copy everything on the product page and paste it here" value=""
            onChange={() => undefined} onPaste={e => { e.preventDefault(); void readText(e.clipboardData.getData('text')) }} />
        </label>
      )}
      <div className="buttons"><button className="primary">Save product</button><button type="button" onClick={onCancel}>Cancel</button></div>
    </form>
  )
}
