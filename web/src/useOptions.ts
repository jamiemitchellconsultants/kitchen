import { useCallback, useEffect, useRef, useState } from 'react'
import type { DesignOption, StoredOption } from './model'
import { useGroup } from './session'

const SAVE_DELAY = 500
const HISTORY = 100

/**
 * The options for a room, saved to the server shortly after each change, with undo.
 * Nothing changes for someone who can only view.
 */
export function useOptions(roomId: string | null, onError: (message: string) => void) {
  // Each save keeps the `api` it was made with, so a change still waiting goes to its own group after another is opened.
  const { api, canEdit } = useGroup()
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
  }, [api, onError])

  useEffect(() => {
    let current = true
    setOptions(null)
    latest.current = []
    if (roomId) api.options(roomId).then(o => { if (current) show(o) }, e => onError(e.message))
    return () => {
      current = false
      for (const id of [...waiting.current.keys()]) void save(id)
    }
  }, [api, roomId, show, save, onError])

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
    if (!canEdit || !before || before.locked) return
    const past = history.current.get(id) ?? []
    if (!merge || past.length === 0) history.current.set(id, [...past.slice(-HISTORY), before])
    put(id, edit(before))
  }, [canEdit, put])

  const undo = useCallback((id: string) => {
    if (!canEdit || latest.current.find(o => o.id === id)?.option.locked) return
    const previous = history.current.get(id)?.pop()
    if (previous) put(id, previous)
  }, [canEdit, put])

  const add = useCallback((option: StoredOption) => show([...latest.current, option]), [show])

  const copy = useCallback(async (id: string) => {
    if (waiting.current.has(id)) await save(id)
    const original = latest.current.find(o => o.id === id)!
    const saved = await api.copyOption(id, `${original.option.name} (copy)`.slice(-200))
    add(saved)
    return saved
  }, [api, add, save])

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
  }, [api, show, save])

  const remove = useCallback(async (id: string) => {
    window.clearTimeout(waiting.current.get(id))
    waiting.current.delete(id)
    setUnsaved(waiting.current.size)
    await api.deleteOption(id)
    show(latest.current.filter(o => o.id !== id))
  }, [api, show])

  return { options, unsaved: unsaved > 0, change, undo, add, copy, setLocked, remove }
}
