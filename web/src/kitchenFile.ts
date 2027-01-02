import type { KitchenFile, Room } from './model'

const isRoom = (value: unknown): value is Room => Array.isArray((value as Room | null | undefined)?.corners)

/** Reads a file exported from the planner, or a room shared from the phone. The server checks the details. */
export function readKitchenFile(text: string): KitchenFile {
  let found: unknown
  try { found = JSON.parse(text) } catch { /* Refused below. */ }
  if (isRoom(found)) return { room: found, options: [] }
  const kitchen = found as Partial<KitchenFile> | null | undefined
  if (!isRoom(kitchen?.room) || !Array.isArray(kitchen.options)) throw new Error("That isn't a kitchen file.")
  return { room: kitchen.room, options: kitchen.options }
}
