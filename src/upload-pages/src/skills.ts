import { readFile } from "node:fs/promises"
import path from "node:path"
import { strFromU8 } from "fflate"
import { parse as parseYaml } from "yaml"
import { checkSize, entriesOf, readZip, slug, WINDOWS_RESERVED, type Installed, type Package } from "./upload.ts"

export const skillsDirectory = (config: string) => path.join(config, "skills")

function frontmatter(markdown: string) {
  const match = /^﻿?---\r?\n([\s\S]*?)\r?\n---[ \t]*(\r?\n|$)/.exec(markdown)
  if (!match) return undefined
  let data: unknown
  try {
    data = parseYaml(match[1])
  } catch (cause) {
    // Many published skills have an unquoted ": " in the description, which is not valid YAML.
    const field = (key: string) => new RegExp(`^${key}:[ \\t]*(.+)$`, "m").exec(match[1])?.[1]?.trim()
    const name = field("name")
    const description = field("description")
    if (!description) throw new Error(`SKILL.md has invalid frontmatter: ${(cause as Error).message}`)
    return { name: name ?? "", description }
  }
  const record = (data && typeof data === "object" ? data : {}) as Record<string, unknown>
  const text = (key: string) => (record[key] == null ? "" : String(record[key]).trim())
  return { name: text("name"), description: text("description") }
}

function toSkill(files: Map<string, Uint8Array>, fallbackName: string): Package {
  const meta = frontmatter(strFromU8(files.get("SKILL.md")!))
  if (!meta) throw new Error(`"${fallbackName}": SKILL.md must start with a --- block that has name and description`)
  if (!meta.description) throw new Error(`"${meta.name || fallbackName}": SKILL.md has no description`)
  const id = slug(meta.name) || slug(fallbackName)
  if (!id || WINDOWS_RESERVED.test(id)) throw new Error(`"${fallbackName}": SKILL.md needs a name with a-z or 0-9`)
  return { id, name: meta.name || id, description: meta.description, files, dependencies: [] }
}

/** Reads a .zip, .skill or .md upload. Writes nothing. */
export function readSkills(filename: string, data: Uint8Array): Package[] {
  checkSize(data)
  const extension = path.extname(filename).toLowerCase()
  const base = path.basename(filename, path.extname(filename))

  if (extension === ".md") {
    return [toSkill(new Map([["SKILL.md", data]]), base.toLowerCase() === "skill" ? "skill" : base)]
  }
  if (extension !== ".zip" && extension !== ".skill") throw new Error("Choose a .zip, .skill or .md file")

  const files = readZip(data)
  const roots = [...files.keys()]
    .filter((file) => path.posix.basename(file).toLowerCase() === "skill.md")
    .map((file) => ({ manifest: file, root: file.slice(0, -"SKILL.md".length) }))
    .sort((a, b) => a.root.length - b.root.length)
    // A SKILL.md inside another skill's folder belongs to that skill.
    .filter(({ root }, index, all) => !all.slice(0, index).some((other) => root.startsWith(other.root)))
  if (roots.length === 0) throw new Error("No SKILL.md found in this file")

  const skills = roots.map(({ manifest, root }) => {
    const own = new Map<string, Uint8Array>()
    for (const [file, content] of files) {
      if (file.startsWith(root)) own.set(file === manifest ? "SKILL.md" : file.slice(root.length), content)
    }
    return toSkill(own, root ? path.posix.basename(root.slice(0, -1)) : base)
  })

  const ids = new Set<string>()
  for (const { id } of skills) {
    if (ids.has(id)) throw new Error(`The file contains two skills named "${id}"`)
    ids.add(id)
  }
  return skills
}

/** Skills that are folders directly in the global skills folder, the ones this plugin can remove. */
export async function listSkills(config: string): Promise<Installed[]> {
  const target = skillsDirectory(config)
  const skills: Installed[] = []
  for (const entry of await entriesOf(target)) {
    const location = path.join(target, entry.name)
    const manifest = await readFile(path.join(location, "SKILL.md"), "utf8").catch(() => undefined)
    if (manifest === undefined) continue
    let meta: ReturnType<typeof frontmatter>
    try {
      meta = frontmatter(manifest)
    } catch {
      meta = undefined
    }
    skills.push({ id: entry.name, name: meta?.name || entry.name, description: meta?.description ?? "", path: location })
  }
  return skills.sort((a, b) => a.name.localeCompare(b.name))
}
