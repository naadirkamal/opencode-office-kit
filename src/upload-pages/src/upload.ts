import { randomUUID } from "node:crypto"
import { existsSync } from "node:fs"
import { mkdir, readdir, rename, rm, writeFile } from "node:fs/promises"
import os from "node:os"
import path from "node:path"
import { unzipSync } from "fflate"

export const MAX_UPLOAD_BYTES = 25 * 1024 * 1024
const MAX_UNPACKED_BYTES = 100 * 1024 * 1024
const MAX_FILES = 3000

/** A skill or plugin found in an upload, with file paths relative to its own folder. */
export interface Package {
  /** The folder name it installs as. */
  id: string
  name: string
  description: string
  files: Map<string, Uint8Array>
  /** npm packages to download when it installs. */
  dependencies: string[]
}

export interface Installed {
  id: string
  name: string
  description: string
  path: string
}

export type Trash = (target: string) => Promise<void>

/** OpenCode's global config folder: ~/.config/opencode unless XDG_CONFIG_HOME moves it. */
export const configDirectory = () =>
  path.join(process.env.XDG_CONFIG_HOME || path.join(os.homedir(), ".config"), "opencode")

export const WINDOWS_RESERVED = /^(con|prn|aux|nul|com\d|lpt\d)(\..*)?$/i

/** A zip entry as a safe relative path, or an error: an upload must never write outside its own folder. */
function safePath(entry: string) {
  const normalized = entry.replaceAll("\\", "/")
  const unsafe =
    normalized.startsWith("/") ||
    normalized
      .split("/")
      .some(
        (part) =>
          part === "" ||
          part === "." ||
          part === ".." ||
          /[<>:"|?*\u0000-\u001f]/.test(part) ||
          /[. ]$/.test(part) ||
          WINDOWS_RESERVED.test(part),
      )
  if (unsafe) throw new Error(`The file contains an unsafe path: ${entry}`)
  return normalized
}

const isJunk = (entry: string) =>
  /(^|[\\/])(__MACOSX|\.git|node_modules)([\\/]|$)/.test(entry) || /(^|[\\/])(\.DS_Store|Thumbs\.db)$/.test(entry)

export const slug = (value: string) =>
  value
    .toLowerCase()
    .replace(/[^a-z0-9]+/g, "-")
    .replace(/^-+|-+$/g, "")
    .slice(0, 64)
    .replace(/-+$/, "")

export function checkSize(data: Uint8Array) {
  if (data.length > MAX_UPLOAD_BYTES) throw new Error("The file is larger than 25 MB")
}

/** The files of a zip by safe relative path, without junk such as `node_modules`. */
export function readZip(data: Uint8Array) {
  let total = 0
  let count = 0
  let limit: string | undefined
  let entries: Record<string, Uint8Array>
  try {
    entries = unzipSync(data, {
      // Sizes are checked before anything is unpacked, so a zip bomb never reaches memory.
      filter: (file) => {
        if (file.name.endsWith("/") || file.name.endsWith("\\") || isJunk(file.name)) return false
        total += file.originalSize
        count += 1
        if (total > MAX_UNPACKED_BYTES) limit = "The upload is larger than 100 MB when unpacked"
        if (count > MAX_FILES) limit = `The upload has more than ${MAX_FILES} files`
        return !limit
      },
    })
  } catch (cause) {
    throw new Error(`This is not a valid zip file: ${(cause as Error).message}`)
  }
  if (limit) throw new Error(limit)

  const files = new Map<string, Uint8Array>()
  const seen = new Set<string>()
  for (const [name, content] of Object.entries(entries)) {
    const safe = safePath(name)
    // Windows and macOS would silently write both to one file.
    if (seen.has(safe.toLowerCase())) throw new Error(`The file contains the same path twice: ${safe}`)
    seen.add(safe.toLowerCase())
    files.set(safe, content)
  }
  return files
}

const SCRIPT = /\.(js|mjs|cjs|ts|py|sh|bash|ps1|bat|cmd|exe|dll|rb|pl|php|vbs|jar)$/i

/** What the confirmation shows. `target` is the folder the packages install into. */
export const describe = (target: string, item: Package) => ({
  id: item.id,
  name: item.name,
  description: item.description,
  scripts: [...item.files.keys()].filter((file) => SCRIPT.test(file)).length,
  exists: existsSync(path.join(target, item.id)),
  dependencies: item.dependencies,
})

/**
 * Installs packages into `target`. Each one is written in full to a staging folder first and then moved into place, so
 * a failed install leaves nothing half-written. A replaced one goes to `trash`.
 *
 * @param prepare - Finishes a staged package, such as downloading its dependencies.
 */
export async function install(
  target: string,
  items: readonly Package[],
  replace: boolean,
  trash: Trash,
  prepare?: (directory: string, item: Package) => Promise<void>,
) {
  const taken = items.filter((item) => existsSync(path.join(target, item.id)))
  if (taken.length && !replace) throw new Error(`Already installed: ${taken.map((item) => item.id).join(", ")}`)

  // Beside the target, not inside it, so OpenCode never discovers a staged copy. Short, since
  // Windows starts no process in a folder whose path is longer than 260 characters.
  const staging = path.join(path.dirname(target), `.skill-upload-${randomUUID().slice(0, 8)}`)
  try {
    for (const item of items) {
      const directory = path.join(staging, "new", item.id)
      for (const [file, content] of item.files) {
        const destination = path.join(directory, ...file.split("/"))
        await mkdir(path.dirname(destination), { recursive: true })
        await writeFile(destination, content)
      }
      await prepare?.(directory, item)
    }
    await mkdir(target, { recursive: true })
    await mkdir(path.join(staging, "old"), { recursive: true })
    for (const item of items) {
      const current = path.join(target, item.id)
      const old = path.join(staging, "old", item.id)
      const replacing = existsSync(current)
      if (replacing) await rename(current, old)
      try {
        await rename(path.join(staging, "new", item.id), current)
      } catch (cause) {
        if (replacing) await rename(old, current)
        throw cause
      }
      if (replacing) await trash(old)
    }
  } finally {
    // A replaced copy that could not go to the trash stays in staging rather than being lost.
    const kept = await readdir(path.join(staging, "old")).catch(() => [])
    if (kept.length === 0) await rm(staging, { recursive: true, force: true })
  }
}

/** The visible entries of a folder; none when it does not exist yet. */
export const entriesOf = (target: string) =>
  readdir(target, { withFileTypes: true }).then(
    (entries) => entries.filter((entry) => !entry.name.startsWith(".")),
    (cause: NodeJS.ErrnoException) => {
      if (cause.code === "ENOENT") return []
      throw cause
    },
  )

/** Moves an installed item to the trash. Only an id from `installed` is accepted, never a path. */
export async function remove(installed: readonly Installed[], id: string, trash: Trash) {
  const item = installed.find((entry) => entry.id === id)
  if (!item) throw new Error(`Not found: ${id}`)
  await trash(item.path)
}
