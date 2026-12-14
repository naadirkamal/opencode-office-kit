import assert from "node:assert/strict"
import { existsSync } from "node:fs"
import { mkdir, mkdtemp, readdir, rm, writeFile } from "node:fs/promises"
import os from "node:os"
import path from "node:path"
import { test } from "node:test"
import { strToU8, zipSync } from "fflate"
import { installDependencies, listPlugins, pluginsDirectory, readPlugin } from "../src/plugins.ts"
import { install, remove } from "../src/upload.ts"

const V2 = 'import { Plugin } from "@opencode/plugin"\nexport default Plugin.define({ id: "demo", setup() {} })\n'
const zip = (files: Record<string, string | object>) =>
  zipSync(
    Object.fromEntries(
      Object.entries(files).map(([file, value]) => [file, strToU8(typeof value === "string" ? value : JSON.stringify(value))]),
    ),
  )

test("reads a package in a folder", () => {
  const plugin = readPlugin(
    "demo-main.zip",
    zip({
      "demo-main/package.json": {
        name: "@acme/demo",
        description: "Demo",
        exports: { ".": { import: "./src/index.ts" } },
        dependencies: { "@opencode/plugin": "latest", "is-number": "7.0.0" },
      },
      "demo-main/src/index.ts": V2,
      "demo-main/node_modules/x/index.js": "x",
    }),
  )
  assert.equal(plugin.id, "acme-demo")
  assert.deepEqual([...plugin.files.keys()].sort(), ["package.json", "src/index.ts"])
  assert.deepEqual(plugin.dependencies, ["is-number"])
})

test("reads a folder without package.json, a GUI-only package and a single file", () => {
  assert.equal(readPlugin("a.zip", zip({ "my-plugin/index.ts": V2 })).id, "my-plugin")
  const gui = { name: "gui", exports: { "./gui-experimental": "./dist/g.cjs" } }
  assert.equal(readPlugin("a.zip", zip({ "package.json": gui, "dist/g.cjs": "x" })).id, "gui")
  const single = readPlugin("Hello World.ts", strToU8(V2))
  assert.equal(single.id, "hello-world")
  assert.deepEqual([...single.files.keys()], ["index.ts"])
})

test("explains uploads that cannot run", () => {
  const v1 = 'import type { Plugin } from "@opencode-ai/plugin"\nexport const X: Plugin = async () => ({})'
  assert.throws(() => readPlugin("old.ts", strToU8(v1)), /OpenCode 1/)
  assert.throws(
    () => readPlugin("c.zip", zip({ "p/.claude-plugin/plugin.json": {}, "p/skills/a/SKILL.md": "x" })),
    /Claude plugin/,
  )
  const unbuilt = { name: "x", exports: { ".": "./dist/index.js" } }
  assert.throws(() => readPlugin("s.zip", zip({ "package.json": unbuilt, "src/index.ts": V2 })), /not built: dist\/index\.js/)
  assert.throws(() => readPlugin("n.zip", zip({ "readme.txt": "x" })), /No OpenCode plugin/)
  assert.throws(() => readPlugin("n.zip", zip({ "package.json": "{" })), /package\.json is not valid/)
  assert.throws(() => readPlugin("opencode-skill-upload.ts", strToU8(V2)), /cannot replace itself/)
  assert.throws(() => readPlugin("x.zip", zip({ "index.ts": V2, "../evil.ts": "x" })), /unsafe path/)
  assert.throws(() => readPlugin("x.md", strToU8("x")), /Choose a/)
})

test("installs with npm dependencies, lists without itself, removes", async () => {
  const config = await mkdtemp(path.join(os.tmpdir(), "plugin upload "))
  const target = pluginsDirectory(config)
  const trash = (item: string) => rm(item, { recursive: true })
  const make = (dependencies: object) =>
    readPlugin("d.zip", zip({ "package.json": { name: "dep-demo", exports: "./index.js", dependencies }, "index.js": V2 }))
  try {
    // A failed download leaves nothing behind.
    const missing = make({ "is-number": "999.0.0" })
    await assert.rejects(install(target, [missing], false, trash, installDependencies), /npm packages/)
    assert.deepEqual(await readdir(config), [])

    await install(target, [make({ "is-number": "7.0.0" })], false, trash, installDependencies)
    assert.ok(existsSync(path.join(target, "dep-demo/node_modules/is-number/package.json")))

    await mkdir(path.join(target, "opencode-skill-upload"))
    await writeFile(path.join(target, "legacy.ts"), V2)
    await writeFile(path.join(target, "notes.txt"), "x")
    const listed = await listPlugins(config)
    assert.deepEqual(listed.map((plugin) => plugin.id), ["dep-demo", "legacy.ts"])
    await remove(listed, "dep-demo", trash)
    await assert.rejects(remove(listed, "opencode-skill-upload", trash), /Not found/)
    assert.equal(existsSync(path.join(target, "dep-demo")), false)
  } finally {
    await rm(config, { recursive: true, force: true })
  }
})

test("reports a folder npm cannot start in instead of crashing", { skip: process.platform !== "win32" }, async () => {
  const base = await mkdtemp(path.join(os.tmpdir(), "long-"))
  const deep = path.join(base, "a".repeat(120), "b".repeat(120), "c".repeat(60))
  await mkdir(deep, { recursive: true })
  const item = { id: "x", name: "x", description: "", files: new Map(), dependencies: ["is-number"] }
  try {
    await assert.rejects(installDependencies(deep, item))
  } finally {
    await rm(base, { recursive: true, force: true })
  }
})