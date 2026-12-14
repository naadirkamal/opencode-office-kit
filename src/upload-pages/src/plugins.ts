import { spawn } from "node:child_process"
import { readFile, stat } from "node:fs/promises"
import path from "node:path"
import { strFromU8 } from "fflate"
import { checkSize, entriesOf, readZip, slug, WINDOWS_RESERVED, type Installed, type Package } from "./upload.ts"

/** This plugin's own folder, which it must not replace or delete while it runs. */
const SELF = "opencode-skill-upload"

/** OpenCode gives plugins its own copy of these. */
const PROVIDED = new Set(["@opencode/plugin", "effect"])

interface Manifest {
  name?: unknown
  description?: unknown
  exports?: unknown
  dependencies?: unknown
}

export const pluginsDirectory = (config: string) => path.join(config, "plugins")

function parseManifest(text: string): Manifest {
  const value: unknown = JSON.parse(text.replace(/^﻿/, ""))
  if (!value || typeof value !== "object" || Array.isArray(value)) throw new Error("not an object")
  return value as Manifest
}

const text = (value: unknown) => (typeof value === "string" ? value.trim() : "")

/** Every file an `exports` value can resolve to, whatever its conditions. */
const targetsOf = (value: unknown): string[] => {
  if (typeof value === "string") return [value.replace(/^\.\//, "")]
  if (value && typeof value === "object") return Object.values(value).flatMap(targetsOf)
  return []
}

/** The server and desktop entry files OpenCode looks for, as its `Host.resolve` does. */
function entryFiles(manifest: Manifest | undefined) {
  if (text(manifest?.name) && manifest?.exports !== undefined) {
    const exports = manifest.exports
    const subpaths =
      exports && typeof exports === "object" && Object.keys(exports).some((key) => key.startsWith("."))
        ? (exports as Record<string, unknown>)
        : { ".": exports }
    return ["./server", ".", "./gui-experimental"].flatMap((key) => targetsOf(subpaths[key]))
  }
  return [
    ...["server", "index"].flatMap((name) => [".ts", ".tsx", ".js", ".mjs"].map((extension) => name + extension)),
    "gui-experimental.cjs",
    "gui-experimental.js",
  ]
}

const SOURCE = /\.(ts|tsx|js|mjs|cjs)$/i

/** OpenCode 1 plugins have another API, and OpenCode 2 does not run them. */
function rejectV1(files: Map<string, Uint8Array>) {
  const sources = [...files].filter(([file]) => SOURCE.test(file) || file === "package.json").map(([, data]) => strFromU8(data))
  if (sources.some((source) => source.includes("@opencode/plugin"))) return
  if (sources.some((source) => source.includes("@opencode-ai/plugin")))
    throw new Error("This plugin is made for OpenCode 1 and does not run in OpenCode 2. Look for a newer version of it.")
}

function checkId(id: string) {
  if (!id || WINDOWS_RESERVED.test(id)) throw new Error("The plugin needs a name with a-z or 0-9")
  if (id === SELF) throw new Error("The uploader cannot replace itself")
  return id
}

/** Reads a .zip with one plugin, or a single .ts or .js plugin file. Writes nothing. */
export function readPlugin(filename: string, data: Uint8Array): Package {
  checkSize(data)
  const extension = path.extname(filename).toLowerCase()
  const base = path.basename(filename, path.extname(filename))

  if (extension === ".ts" || extension === ".js") {
    const files = new Map([[`index${extension}`, data]])
    rejectV1(files)
    return { id: checkId(slug(base)), name: base, description: "", files, dependencies: [] }
  }
  if (extension !== ".zip") throw new Error("Choose a .zip, .ts or .js file")

  const all = readZip(data)
  const depth = (file: string) => file.split("/").length
  const shallowest = (names: readonly string[]) =>
    [...all.keys()].filter((file) => names.includes(path.posix.basename(file))).sort((a, b) => depth(a) - depth(b))[0]
  const anchor = shallowest(["package.json"]) ?? shallowest(entryFiles(undefined))
  const claude = [...all.keys()].some((file) => file.endsWith(".claude-plugin/plugin.json"))
  const notPlugin = () =>
    claude
      ? new Error("This is a Claude plugin, which OpenCode cannot run. If it has skills, upload the same file in Upload Skill.")
      : new Error("No OpenCode plugin found in this file")
  if (!anchor) throw notPlugin()

  const root = anchor.slice(0, -path.posix.basename(anchor).length)
  const files = new Map([...all].filter(([file]) => file.startsWith(root)).map(([file, content]) => [file.slice(root.length), content]))

  let manifest: Manifest | undefined
  const raw = files.get("package.json")
  if (raw) {
    try {
      manifest = parseManifest(strFromU8(raw))
    } catch (cause) {
      throw new Error(`package.json is not valid: ${(cause as Error).message}`)
    }
  }

  rejectV1(files)
  const entries = entryFiles(manifest)
  if (!entries.some((file) => files.has(file))) {
    if (claude || entries.length === 0 || manifest?.exports === undefined) throw notPlugin()
    throw new Error(`The plugin is not built: ${entries[0]} is missing. Download its release, not its source code.`)
  }

  const name = text(manifest?.name) || (root ? path.posix.basename(root.slice(0, -1)) : base)
  const dependencies = manifest?.dependencies && typeof manifest.dependencies === "object" ? manifest.dependencies : {}
  return {
    id: checkId(slug(name)),
    name,
    description: text(manifest?.description),
    files,
    dependencies: Object.keys(dependencies).filter((dependency) => !PROVIDED.has(dependency)),
  }
}

/** Downloads a staged plugin's dependencies with npm, since OpenCode does not for a local plugin. */
export async function installDependencies(directory: string, item: Package) {
  if (item.dependencies.length === 0) return
  await new Promise<void>((resolve, reject) => {
    // npm is a .cmd file on Windows, which only a shell runs. The command is constant; no upload text reaches it.
    const child = spawn("npm install --omit=dev --ignore-scripts --no-audit --no-fund", {
      cwd: directory,
      shell: true,
      windowsHide: true,
      stdio: ["ignore", "ignore", "pipe"],
      timeout: 5 * 60_000,
    })
    let output = ""
    child.stderr.on("data", (chunk) => (output = (output + chunk).slice(-2000)))
    child.on("error", reject)
    // Unhandled, a pipe that fails with the spawn would take the whole app down.
    child.stderr.on("error", reject)
    child.on("close", (code) => {
      if (code === 0) return resolve()
      const reason = output.split("\n").filter((line) => line.trim() && !/A complete log|npm notice/.test(line)).slice(0, 3)
      reject(new Error(`Could not download the plugin's npm packages. ${reason.join(" ").trim() || "Is Node.js installed?"}`))
    })
  })
}

/** Plugins in the global plugins folder, without this one. */
export async function listPlugins(config: string): Promise<Installed[]> {
  const target = pluginsDirectory(config)
  const plugins: Installed[] = []
  for (const entry of await entriesOf(target)) {
    const location = path.join(target, entry.name)
    if (entry.name === SELF) continue
    const info = await stat(location).catch(() => undefined)
    if (!info || (info.isFile() && !/\.(ts|js)$/.test(entry.name))) continue
    const manifest = info.isDirectory()
      ? await readFile(path.join(location, "package.json"), "utf8")
          .then(parseManifest)
          .catch(() => undefined)
      : undefined
    plugins.push({
      id: entry.name,
      name: text(manifest?.name) || entry.name,
      description: text(manifest?.description),
      path: location,
    })
  }
  return plugins.sort((a, b) => a.name.localeCompare(b.name))
}
