// Evaluates the built bundle the way OpenCode Desktop 2.5.1 does in each process (its evaluator is not published).
import assert from "node:assert/strict"
import { existsSync } from "node:fs"
import { mkdtemp, readFile, rm } from "node:fs/promises"
import { createRequire, isBuiltin } from "node:module"
import os from "node:os"
import path from "node:path"
import { strToU8, zipSync } from "fflate"
import * as effect from "effect"
import * as mainSdk from "@opencode/plugin/gui/main"

const mainOnlyModule = (name) => name === "electron" || isBuiltin(name)
function inertModule() {
  const placeholder = new Proxy(function () {}, {
    get: (_, key) => (key === "then" ? undefined : key === Symbol.toPrimitive ? () => "inert" : placeholder),
    set: () => true,
    apply: () => placeholder,
    construct: () => placeholder,
  })
  return placeholder
}
function evaluatePluginBundle(code, host) {
  const module = { exports: {} }
  new Function("require", "module", "exports", code)(host.require, module, module.exports)
  const plugin = module.exports.default
  return { definition: plugin, setup: plugin.setup, main: plugin.main }
}

const require = createRequire(import.meta.url)
const code = await readFile(new URL("../dist/gui-experimental.cjs", import.meta.url), "utf8")
const root = await mkdtemp(path.join(os.tmpdir(), "skill-bundle-"))
process.env.XDG_CONFIG_HOME = root
const skillsDir = path.join(root, "opencode", "skills")

const electron = {
  shell: { trashItem: (target) => rm(target, { recursive: true }), openPath: async () => "" },
}
try {
  const main = evaluatePluginBundle(code, {
    process: "main",
    require: (name) => {
      if (name === "electron") return electron
      if (name === "effect") return effect
      if (name.startsWith("@opencode/plugin/gui")) return mainSdk
      if (mainOnlyModule(name)) return require(name)
      return inertModule(name)
    },
  })
  let impl
  let token
  main.main({ provide: (t, i) => t.id.endsWith(".skills") && ((token = t), (impl = i)), log: { write() {} } })
  assert.equal(token.id, "opencode-skill-upload.skills")

  const base64 = Buffer.from(
    zipSync({ "demo/SKILL.md": strToU8("---\nname: demo\ndescription: Demo skill\n---\nHi"), "demo/run.ps1": strToU8("1") }),
  ).toString("base64")
  const input = { filename: "demo.zip", base64 }
  assert.deepEqual(await impl.inspect(input), [
    { id: "demo", name: "demo", description: "Demo skill", scripts: 1, exists: false, dependencies: [] },
  ])
  await impl.install({ ...input, replace: false })
  assert.ok(existsSync(path.join(skillsDir, "demo", "SKILL.md")))
  assert.equal((await impl.list()).length, 1)
  await impl.remove("demo")
  assert.equal((await impl.list()).length, 0)

  const window = evaluatePluginBundle(code, {
    process: "window",
    require: (name) => {
      if (mainOnlyModule(name)) return inertModule(name)
      if (name === "effect") return effect
      // Only evaluation and registration are checked here, not rendering.
      if (name.startsWith("@opencode/plugin/gui")) return { ...mainSdk, SettingsPage: "settings-page" }
      return inertModule(name)
    },
  })
  const added = []
  window.setup({ main: () => ({}), ui: {}, t: (key) => window.definition.i18n.en[key], add: (...args) => added.push(args) })
  assert.deepEqual(added.map(([, page]) => page.title), ["Upload Skill", "Upload Plugin"])
  console.log("bundle ok in main and window")
} finally {
  await rm(root, { recursive: true, force: true })
}
