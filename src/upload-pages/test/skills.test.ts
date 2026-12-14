import assert from "node:assert/strict"
import { existsSync } from "node:fs"
import { mkdtemp, readdir, readFile, rm } from "node:fs/promises"
import os from "node:os"
import path from "node:path"
import { afterEach, beforeEach, test } from "node:test"
import { strToU8, zipSync } from "fflate"
import { listSkills, readSkills as readUpload, skillsDirectory } from "../src/skills.ts"
import { describe, install, remove } from "../src/upload.ts"

const manifest = (name: string, description = "Does a thing") =>
  strToU8(`---\nname: ${name}\ndescription: ${description}\n---\n\nBody\n`)
const zip = (files: Record<string, Uint8Array>) => zipSync(files)

const list = async (config: string) => (await listSkills(config)).map(({ path: _, ...skill }) => skill)
let config: string
let trashed: string[]
const trash = async (target: string) => {
  trashed.push(path.basename(target))
  await rm(target, { recursive: true })
}

beforeEach(async () => {
  config = await mkdtemp(path.join(os.tmpdir(), "skill-upload-"))
  trashed = []
})
afterEach(() => rm(config, { recursive: true, force: true }))

test("reads a zip with the skill in a folder, skipping junk", () => {
  const [skill, ...rest] = readUpload(
    "x.zip",
    zip({
      "my-skill/SKILL.md": manifest("my-skill"),
      "my-skill/scripts/run.py": strToU8("print(1)"),
      "__MACOSX/my-skill/._SKILL.md": strToU8("junk"),
      "my-skill/.DS_Store": strToU8("junk"),
    }),
  )
  assert.equal(rest.length, 0)
  assert.deepEqual([...skill.files.keys()].sort(), ["SKILL.md", "scripts/run.py"])
  assert.equal(describe(skillsDirectory(config), skill).scripts, 1)
})

test("reads a .skill with SKILL.md at the root, and a bare .md", () => {
  assert.equal(readUpload("a.skill", zip({ "SKILL.md": manifest("Git Release") }))[0].id, "git-release")
  assert.equal(readUpload("SKILL.md", manifest("solo"))[0].id, "solo")
})

test("reads several skills and keeps nested SKILL.md with its parent", () => {
  const skills = readUpload(
    "repo.zip",
    zip({
      "repo/a/SKILL.md": manifest("a"),
      "repo/a/examples/SKILL.md": manifest("nested"),
      "repo/b/SKILL.md": manifest("b"),
    }),
  )
  assert.deepEqual(skills.map((skill) => skill.id).sort(), ["a", "b"])
})

test("accepts folded and unquoted-colon descriptions", () => {
  assert.equal(readUpload("SKILL.md", manifest("f", ">\n  one\n  two"))[0].description, "one two")
  assert.equal(readUpload("SKILL.md", manifest("c", "Use when: x: y"))[0].description, "Use when: x: y")
})

test("rejects unsafe and invalid uploads", () => {
  for (const bad of ["../evil.txt", "/abs.txt", "C:/x.txt", "a/../../x", "..\\evil.txt", "nul.txt"]) {
    assert.throws(() => readUpload("x.zip", zip({ "SKILL.md": manifest("x"), [bad]: strToU8("x") })), /unsafe path/, bad)
  }
  assert.throws(() => readUpload("x.zip", zip({ "SKILL.md": manifest("x"), "a.md": strToU8(""), "A.md": strToU8("") })), /twice/)
  assert.throws(() => readUpload("x.zip", zip({ "readme.txt": strToU8("x") })), /No SKILL.md/)
  assert.throws(() => readUpload("x.zip", strToU8("not a zip")), /valid zip/)
  assert.throws(() => readUpload("x.exe", strToU8("x")), /Choose a/)
  assert.throws(() => readUpload("SKILL.md", strToU8("no frontmatter")), /must start with/)
  assert.throws(() => readUpload("SKILL.md", strToU8("---\nname: x\n---\n")), /no description/)
  assert.throws(() => readUpload("x.zip", zip({ "SKILL.md": manifest("x"), big: new Uint8Array(101 * 1024 * 1024) })), /100 MB/)
})

test("installs, refuses to overwrite, replaces, lists and removes", async () => {
  const v1 = readUpload("x.zip", zip({ "SKILL.md": manifest("demo", "v1"), "old.txt": strToU8("old") }))
  await install(skillsDirectory(config), v1, false, trash)
  assert.deepEqual(await list(config), [{ id: "demo", name: "demo", description: "v1" }])

  const v2 = readUpload("x.zip", zip({ "SKILL.md": manifest("demo", "v2"), "ref/new.txt": strToU8("new") }))
  assert.equal(describe(skillsDirectory(config), v2[0]).exists, true)
  await assert.rejects(install(skillsDirectory(config), v2, false, trash), /Already installed/)
  assert.equal((await list(config))[0].description, "v1")

  await install(skillsDirectory(config), v2, true, trash)
  assert.equal((await list(config))[0].description, "v2")
  assert.equal(existsSync(path.join(config, "skills/demo/old.txt")), false)
  assert.equal(await readFile(path.join(config, "skills/demo/ref/new.txt"), "utf8"), "new")
  assert.deepEqual(trashed, ["demo"])
  assert.deepEqual(await readdir(config), ["skills"])

  await assert.rejects(remove(await listSkills(config), "..", trash), /Not found/)
  await remove(await listSkills(config), "demo", trash)
  assert.deepEqual(await list(config), [])
})
