import { useCallback, useEffect, useRef, useState } from 'react'
import { api } from './api'
import type { DesignOption, StoredOption } from './model'

const SAVE_DELAY = 500
const HISTORY = 100

/** The options for a room, saved to the server shortly after each change, with undo. */
export function useOptions(roomId: string | null, onError: (message: string) => void) {
  const [options, setOptions] = useState<StoredOption[] | null>(null)
  const [unsaved, setUnsaved] = useState(0)
  const latest = useRef<StoredOption[]>([])
  const waiting = useRef(new Map<string, number>())
  const history = useRef(new Map<string, DesignOption[]>())

  const show = useCallback((next: StoredOption[]) => {
    latest.current = next
    setOptions(next)
  }, [])

  const save = useCallback(async (id: string, keepalive = false) => {
    window.clearTimeout(waiting.current.get(id))
    waiting.current.delete(id)
    const option = latest.current.find(o => o.id === id)?.option
    if (!option) return
    try {
      await api.saveOption(id, option, keepalive)
      setUnsaved(waiting.current.size)
    } catch (e) {
      // Keep it marked as unsaved. The next change tries again.
      onError(`Your last change isn't saved. ${(e as Error).message}`)
    }
  }, [onError])

  useEffect(() => {
    let current = true
    setOptions(null)
    latest.current = []
    if (roomId) api.options(roomId).then(o => { if (current) show(o) }, e => onError(e.message))
    return () => {
      current = false
      for (const id of [...waiting.current.keys()]) void save(id)
    }
  }, [roomId, show, save, onError])

  useEffect(() => {
    const flush = () => { for (const id of [...waiting.current.keys()]) void save(id, true) }
    window.addEventListener('pagehide', flush)
    return () => window.removeEventListener('pagehide', flush)
  }, [save])

  const put = useCallback((id: string, option: DesignOption) => {
    show(latest.current.map(o => (o.id === id ? { ...o, option } : o)))
    window.clearTimeout(waiting.current.get(id))
    waiting.current.set(id, window.setTimeout(() => void save(id), SAVE_DELAY))
    setUnsaved(waiting.current.size)
  }, [show, save])

  /** `merge` folds a change into the one before, so that a drag or a run of typing is one undo step. */
  const change = useCallback((id: string, edit: (option: DesignOption) => DesignOption, merge = false) => {
    const before = latest.current.find(o => o.id === id)?.option
    if (!before || before.locked) return
    const past = history.current.get(id) ?? []
    if (!merge || past.length === 0) history.current.set(id, [...past.slice(-HISTORY), before])
    put(id, edit(before))
  }, [put])

  const undo = useCallback((id: string) => {
    if (latest.current.find(o => o.id === id)?.option.locked) return
    const previous = history.current.get(id)?.pop()
    if (previous) put(id, previous)
  }, [put])

  const add = useCallback((option: StoredOption) => show([...latest.current, option]), [show])

  const copy = useCallback(async (id: string) => {
    if (waiting.current.has(id)) await save(id)
    const original = latest.current.find(o => o.id === id)!
    const saved = await api.copyOption(id, `${original.option.name} (copy)`.slice(-200))
    add(saved)
    return saved
  }, [add, save])

  const setLocked = useCallback(async (id: string, locked: boolean) => {
    const mark = (to: boolean) =>
      show(latest.current.map(o => (o.id === id ? { ...o, option: { ...o.option, locked: to || undefined } } : o)))
    // Saved by itself, because the server refuses to unlock an option and change it in one go.
    if (waiting.current.has(id)) await save(id)
    const option = latest.current.find(o => o.id === id)!.option
    if (locked) mark(true)
    try {
      await api.saveOption(id, { ...option, locked: locked || undefined })
      mark(locked)
    } catch (e) {
      mark(!locked)
      throw e
    }
  }, [show, save])

  const remove = useCallback(async (id: string) => {
    window.clearTimeout(waiting.current.get(id))
    waiting.current.delete(id)
    setUnsaved(waiting.current.size)
    await api.deleteOption(id)
    show(latest.current.filter(o => o.id !== id))
  }, [show])

  return { options, unsaved: unsaved > 0, change, undo, add, copy, setLocked, remove }
}
