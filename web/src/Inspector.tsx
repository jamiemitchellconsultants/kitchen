import { useEffect, useState } from 'react'
import { money, shopOf } from './products'
import { defaultFinishes, hingeOf, modelOf, type DesignOption, type Finishes, type Hinge, type Placement } from './model'

/** A number that takes effect as you type, and goes back to the last good value if you leave it unfinished. */
function NumberField({ label, value, min, max = 50000, onChange }: {
  label: string; value: number; min: number; max?: number; onChange: (value: number) => void
}) {
  const [text, setText] = useState(String(value))
  useEffect(() => { setText(String(value)) }, [value])
  return (
    <label>
      {label}
      <input
        type="number" value={text} min={min} max={max}
        onChange={e => {
          setText(e.target.value)
          const n = Number(e.target.value)
          if (e.target.value !== '' && n >= min && n <= max && n !== value) onChange(n)
        }}
        onBlur={() => setText(String(value))}
      />
    </label>
  )
}

/** A name that can't be left empty. */
export function NameField({ value, onChange }: { value: string; onChange: (value: string) => void }) {
  const [text, setText] = useState(value)
  useEffect(() => { setText(value) }, [value])
  return (
    <label className="wide">
      Name
      <input
        value={text} maxLength={200} onBlur={() => setText(value)}
        onChange={e => { setText(e.target.value); if (e.target.value.trim()) onChange(e.target.value) }}
      />
    </label>
  )
}

export function UnitEditor({ unit, locked, onChange, onCopy, onDelete }: {
  unit: Placement; locked: boolean; onChange: (unit: Placement) => void; onCopy: () => void; onDelete: () => void
}) {
  const hinge = hingeOf(unit)
  const number = (key: 'width' | 'depth' | 'height' | 'x' | 'y' | 'elevation', label: string, min: number) => (
    <NumberField label={label} value={unit[key]} min={min} onChange={n => onChange({ ...unit, [key]: Math.round(n) })} />
  )
  return (
    <section>
      <h2>Selected unit</h2>
      <fieldset disabled={locked}>
        <NameField value={unit.label} onChange={label => onChange({ ...unit, label })} />
        {unit.product && (
          <p>
            {unit.product.price === undefined ? 'No price' : money(unit.product.price)}
            {unit.product.url && <> from <a href={unit.product.url} target="_blank" rel="noreferrer">{shopOf(unit.product.url)}</a></>}{' '}
            <button onClick={() => onChange({ ...unit, product: undefined })}>Make generic</button>
          </p>
        )}
        <div className="fields">
          {number('width', 'Width', 1)}
          {number('depth', 'Depth', 1)}
          {number('height', 'Height', 1)}
          {number('elevation', 'Above floor', 0)}
          {number('x', 'Centre X', -50000)}
          {number('y', 'Centre Y', -50000)}
          {modelOf(unit) === 'cutOut' && (
            <NumberField label="Rounding" value={unit.rounding ?? 0} min={0} onChange={n => onChange({ ...unit, rounding: Math.round(n) || undefined })} />
          )}
          {modelOf(unit) === 'worktop' && (['left', 'right'] as const).map(side => (
            <NumberField key={side} label={`Round front ${side}`} value={unit.frontCorners?.[side] ?? 0} min={0} onChange={n => {
              const corners = { ...unit.frontCorners, [side]: Math.round(n) || undefined }
              onChange({ ...unit, frontCorners: corners.left || corners.right ? corners : undefined })
            }} />
          ))}
          {hinge && (
            <label>
              Hinged on
              <select value={hinge} onChange={e => onChange({ ...unit, hinge: e.target.value as Hinge })}>
                <option value="left">Left</option>
                <option value="right">Right</option>
                {(hinge === 'both' || unit.kind !== 'appliance') && <option value="both">Both, in a pair</option>}
              </select>
            </label>
          )}
        </div>
        <div className="buttons">
          <button onClick={() => onChange({ ...unit, rotation: (unit.rotation + 90) % 360 })}>Turn 90°</button>
          <button onClick={onCopy}>Duplicate</button>
          <button className="danger" onClick={onDelete}>Delete</button>
        </div>
      </fieldset>
    </section>
  )
}

const choices = {
  worktop: { oak: 'Oak', walnut: 'Walnut', white: 'White stone', grey: 'Grey stone', black: 'Black stone', paleStone: 'Pale sintered stone' },
  floor: { stoneTile: 'Stone tile', darkTile: 'Dark tile', oak: 'Oak boards', walnut: 'Walnut boards', metallicResin: 'Dark grey metallic resin' },
  splashback: { none: 'None', metroTile: 'Metro tiles', worktop: 'Same as worktop' },
  sheen: { satin: 'Satin', gloss: 'High gloss' },
  handles: { bar: 'Bar handles', none: 'No handles' },
}
const doorColours = ['#f2f2ee', '#d9d4c7', '#a9b5a2', '#5f7161', '#b4c2cc', '#2f4250', '#3a3a3c', '#b98d5f']

export function FinishesEditor({ option, locked, onChange }: { option: DesignOption; locked: boolean; onChange: (finishes: Finishes) => void }) {
  const f = option.finishes ?? defaultFinishes
  const pick = <K extends keyof typeof choices>(key: K, label: string) => (
    <label>
      {label}
      <select value={f[key] ?? Object.keys(choices[key])[0]} onChange={e => onChange({ ...f, [key]: e.target.value })}>
        {Object.entries(choices[key]).map(([value, name]) => <option key={value} value={value}>{name}</option>)}
      </select>
    </label>
  )
  return (
    <section>
      <h2>Finishes</h2>
      <fieldset disabled={locked}>
        <div className="swatches" role="group" aria-label="Door colours">
          {doorColours.map(c => (
            <button key={c} style={{ background: c }} aria-label={`Doors ${c}`} aria-pressed={f.doors === c} onClick={() => onChange({ ...f, doors: c })} />
          ))}
        </div>
        <div className="fields">
          <label>Doors<input type="color" value={f.doors} onChange={e => onChange({ ...f, doors: e.target.value })} /></label>
          <label>Wall unit doors<input type="color" value={f.wallDoors ?? f.doors} onChange={e => onChange({ ...f, wallDoors: e.target.value })} /></label>
          {pick('sheen', 'Door finish')}
          {pick('handles', 'Handles')}
          <label>Walls<input type="color" value={f.walls} onChange={e => onChange({ ...f, walls: e.target.value })} /></label>
          {pick('worktop', 'Worktop')}
          {pick('floor', 'Floor')}
          {pick('splashback', 'Splashback')}
        </div>
      </fieldset>
    </section>
  )
}
