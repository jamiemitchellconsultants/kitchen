import { useCallback, useEffect, useRef, useState } from 'react'
import type { DesignOption, StoredOption } from './model'
import { useGroup, useLoad, useSession, type OnError } from './session'

const HISTORY = 100

/**
 * The options for a room, saved to the server shortly after each change, with undo.
 * Nothing changes for someone who can only view.
 */
export function useOptions(roomId: string, onError: OnError) {
  const { api, canEdit } = useGroup()
  const { saving } = useSession()
  const [options, setOptions] = useState<StoredOption[] | null>(null)
  const [refusals, setRefusals] = useState(0)
  const latest = useRef<StoredOption[]>([])
  const history = useRef(new Map<string, DesignOption[]>())

  const show = useCallback((next: StoredOption[]) => {
    latest.current = next
    setOptions(next)
  }, [])

  useLoad(() => saving.load(api, roomId), show, onError, [api, roomId, refusals])

  // A refused change is only on this page, so go back to what the server has.
  useEffect(() => saving.watch(event => {
    if (event.kind !== 'refused' || event.roomId !== roomId) return
    history.current.delete(event.id)
    setRefusals(n => n + 1)
  }), [saving, roomId])

  useEffect(() => () => { void saving.sendAll(roomId) }, [saving, roomId])

  const put = useCallback((id: string, option: DesignOption) => {
    show(latest.current.map(o => (o.id === id ? { ...o, option } : o)))
    saving.put({ api, roomId, id, option })
  }, [api, roomId, saving, show])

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
    if (!(await saving.send(id))) throw new Error("This option can't be copied until your last change to it is saved.")
    const original = latest.current.find(o => o.id === id)!
    const saved = await api.copyOption(id, `${original.option.name} (copy)`.slice(-200))
    add(saved)
    return saved
  }, [api, saving, add])

  const setLocked = useCallback(async (id: string, locked: boolean) => {
    const mark = (to: boolean) =>
      show(latest.current.map(o => (o.id === id ? { ...o, option: { ...o.option, locked: to || undefined } } : o)))
    const { option } = latest.current.find(o => o.id === id)!
    if (locked) mark(true)
    try {
      // Saved by itself, because the server refuses to unlock an option and change it in one go.
      if (!(await saving.send(id))) throw new Error("This option can't be locked until your last change to it is saved.")
      await saving.deliver({ api, roomId, id, option: { ...option, locked: locked || undefined } })
      mark(locked)
    } catch (e) {
      mark(!locked)
      throw e
    }
  }, [api, roomId, saving, show])

  const remove = useCallback(async (id: string) => {
    const waiting = await saving.take(id)
    try {
      await api.deleteOption(id)
    } catch (e) {
      // As it is now, because it may have been changed and saved meanwhile.
      if (waiting) saving.putBack({ ...waiting, option: latest.current.find(o => o.id === id)?.option ?? waiting.option })
      throw e
    }
    await saving.take(id)
    show(latest.current.filter(o => o.id !== id))
  }, [api, saving, show])

  return { options, change, undo, add, copy, setLocked, remove }
}
