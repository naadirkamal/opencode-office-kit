import { mkdir } from "node:fs/promises"
import { shell } from "electron"
import { createResource, createSignal, For, Show } from "solid-js"
import { Plugin, SettingsPage } from "@opencode/plugin/gui"
import { Plugins, Skills } from "./contract"
import { installDependencies, listPlugins, pluginsDirectory, readPlugin } from "./plugins"
import { listSkills, readSkills, skillsDirectory } from "./skills"
import { configDirectory, describe, install, remove, type Installed, type Package } from "./upload"

const MAX_MB = 25

const messageOf = (cause: unknown) => (cause instanceof Error ? cause.message : String(cause))

const toBase64 = (file: File) =>
  new Promise<string>((resolve, reject) => {
    const reader = new FileReader()
    reader.onload = () => resolve(String(reader.result).split(",")[1] ?? "")
    reader.onerror = () => reject(reader.error)
    reader.readAsDataURL(file)
  })

const wait = (ms: number) => new Promise((resolve) => setTimeout(resolve, ms))

export default Plugin.define({
  i18n: {
    en: {
      "skill.title": "Upload Skill",
      "skill.description": "Add skills to OpenCode from a .zip, .skill or SKILL.md file.",
      "skill.drop": "Drop a skill file here",
      "skill.hint": ".zip, .skill or .md, up to 25 MB. Only upload skills from sources you trust.",
      "skill.failed": "Could not install the skill",
      "skill.done": "Skill installed",
      "skill.install": "Install this skill?",
      "skill.replace": "Replace the installed skill?",
      "skill.installed": "Installed skills",
      "skill.empty": "No skills yet",
      "plugin.title": "Upload Plugin",
      "plugin.description": "Add OpenCode 2 plugins from a .zip, .ts or .js file.",
      "plugin.drop": "Drop a plugin file here",
      "plugin.hint": ".zip, .ts or .js, up to 25 MB. Plugins run with full access to this computer. Only upload ones you trust.",
      "plugin.failed": "Could not install the plugin",
      "plugin.done": "Plugin installed and running",
      "plugin.doneUnknown": "Plugin installed",
      "plugin.doneUnknownHint": "OpenCode has not loaded it yet. Check it in Settings > Extensions > Plugins.",
      "plugin.broken": "Plugin installed, but OpenCode could not start it",
      "plugin.install": "Install this plugin?",
      "plugin.replace": "Replace the installed plugin?",
      "plugin.installed": "Installed plugins",
      "plugin.empty": "No uploaded plugins yet",
      "plugin.warning": "It will run with full access to this computer.",
      "plugin.notRunning": "Not running: {{error}}",
      "upload.section": "Upload",
      "upload.over": "Release to upload",
      "upload.button": "Choose file",
      "upload.tooLarge": "The file is larger than 25 MB",
      "confirm.install": "Install",
      "confirm.replace": "Replace",
      "confirm.scripts": "Contains {{count}} script file(s) that the agent may run.",
      "confirm.dependencies": "Downloads from npm: {{names}}.",
      "confirm.exists": "Already installed. The old version goes to the Recycle Bin.",
      "installed.failed": "Could not read the folder",
      "installed.open": "Open folder",
      "remove.button": "Delete",
      "remove.title": "Delete {{name}}?",
      "remove.description": "Its folder goes to the Recycle Bin.",
      "remove.failed": "Could not delete it",
    },
  },

  main(ctx) {
    const config = configDirectory()
    const trash = (target: string) => shell.trashItem(target)

    const implement = (kind: {
      directory: string
      read: (filename: string, data: Uint8Array) => Package[]
      list: () => Promise<Installed[]>
      prepare?: (directory: string, item: Package) => Promise<void>
    }) => {
      const read = (input: { filename: string; base64: string }) =>
        kind.read(input.filename, new Uint8Array(Buffer.from(input.base64, "base64")))
      return {
        inspect: (input: { filename: string; base64: string }) =>
          read(input).map((item) => describe(kind.directory, item)),
        install: async (input: { filename: string; base64: string; replace: boolean }) => {
          const items = read(input)
          await install(kind.directory, items, input.replace, trash, kind.prepare)
          ctx.log.write("info", "upload installed", { directory: kind.directory, ids: items.map((item) => item.id) })
        },
        list: kind.list,
        remove: async (id: string) => remove(await kind.list(), id, trash),
        openFolder: async () => {
          await mkdir(kind.directory, { recursive: true })
          const error = await shell.openPath(kind.directory)
          if (error) throw new Error(error)
        },
      }
    }

    ctx.provide(
      Skills,
      implement({ directory: skillsDirectory(config), read: readSkills, list: () => listSkills(config) }),
    )
    ctx.provide(
      Plugins,
      implement({
        directory: pluginsDirectory(config),
        read: (filename, data) => [readPlugin(filename, data)],
        list: () => listPlugins(config),
        prepare: installDependencies,
      }),
    )
  },

  setup(ctx) {
    const ui = ctx.ui

    const fail = (title: string, cause: unknown) =>
      ctx.toast.show({ variant: "error", title, description: messageOf(cause), duration: 10_000 })

    /** What OpenCode says about the local plugins it loaded, by lower-cased path. */
    const pluginStates = async () => {
      const { data } = await ctx.client.plugin.list()
      return new Map(
        data.flatMap((plugin) =>
          plugin.source.type === "local" ? [[plugin.source.path.toLowerCase(), plugin.state] as const] : [],
        ),
      )
    }

    const Page = (props: { kind: "skill" | "plugin" }) => {
      const kind = props.kind
      const api = kind === "skill" ? ctx.main(Skills) : ctx.main(Plugins)
      let picker!: HTMLInputElement
      const [busy, setBusy] = createSignal(false)
      const [over, setOver] = createSignal(false)
      const [installed, { refetch }] = createResource(async () => {
        const items = await api.list()
        // The list is still useful when the server does not answer.
        const states = kind === "plugin" ? await pluginStates().catch(() => undefined) : undefined
        return items.map((item) => {
          const state = states?.get(item.path.toLowerCase())
          return { ...item, error: state?.status === "failed" ? state.error : undefined }
        })
      })

      /** Waits for OpenCode to load a plugin, so a broken one is reported here and not only in its logs. */
      const reportPlugin = async (id: string, name: string) => {
        const location = (await api.list()).find((item) => item.id === id)?.path.toLowerCase()
        for (let attempt = 0; attempt < 15; attempt++) {
          // A replaced plugin still shows its old state until OpenCode notices the change.
          await wait(1000)
          const state = await pluginStates().then(
            (states) => (location ? states.get(location) : undefined),
            () => undefined,
          )
          if (state?.status === "active" && attempt >= 2)
            return ctx.toast.show({ variant: "success", title: ctx.t("plugin.done"), description: name })
          if (state?.status === "failed" && attempt >= 2) return fail(ctx.t("plugin.broken"), state.error)
        }
        ctx.toast.show({ title: ctx.t("plugin.doneUnknown"), description: ctx.t("plugin.doneUnknownHint") })
      }

      const upload = async (file: File | undefined) => {
        if (!file || busy()) return
        setBusy(true)
        try {
          if (file.size > MAX_MB * 1024 * 1024) throw new Error(ctx.t("upload.tooLarge"))
          const input = { filename: file.name, base64: await toBase64(file) }
          const found = await api.inspect(input)
          const replace = found.some((item) => item.exists)
          const ok = await ctx.dialogs.confirm({
            title: ctx.t(`${kind}.${replace ? "replace" : "install"}`),
            description: found
              .map((item) =>
                [
                  item.description ? `${item.name}: ${item.description.slice(0, 240)}` : `${item.name}.`,
                  kind === "plugin" ? ctx.t("plugin.warning") : "",
                  kind === "skill" && item.scripts ? ctx.t("confirm.scripts", { count: item.scripts }) : "",
                  item.dependencies.length
                    ? ctx.t("confirm.dependencies", { names: item.dependencies.join(", ") })
                    : "",
                  item.exists ? ctx.t("confirm.exists") : "",
                ]
                  .filter(Boolean)
                  .join(" "),
              )
              .join("\n\n"),
            confirm: ctx.t(replace ? "confirm.replace" : "confirm.install"),
            danger: replace,
          })
          if (!ok) return
          await api.install({ ...input, replace })
          if (kind === "plugin") {
            void refetch()
            await reportPlugin(found[0].id, found[0].name)
            return
          }
          ctx.toast.show({
            variant: "success",
            title: ctx.t("skill.done"),
            description: found.map((item) => item.name).join(", "),
          })
        } catch (cause) {
          fail(ctx.t(`${kind}.failed`), cause)
        } finally {
          setBusy(false)
          void refetch()
        }
      }

      const removeItem = async (item: { id: string; name: string }) => {
        const ok = await ctx.dialogs.confirm({
          title: ctx.t("remove.title", { name: item.name }),
          description: ctx.t("remove.description"),
          confirm: ctx.t("remove.button"),
          danger: true,
        })
        if (!ok) return
        try {
          await api.remove(item.id)
        } catch (cause) {
          fail(ctx.t("remove.failed"), cause)
        } finally {
          void refetch()
        }
      }

      // Handled here and stopped, so the app does not also attach the file to the prompt.
      const drag = (event: DragEvent, isOver: boolean) => {
        event.preventDefault()
        event.stopPropagation()
        setOver(isOver)
      }

      return (
        <ui.SettingsLayout title={ctx.t(`${kind}.title`)} description={ctx.t(`${kind}.description`)}>
          <ui.SettingsSection title={ctx.t("upload.section")}>
            <div
              onDragEnter={(event) => drag(event, true)}
              onDragOver={(event) => drag(event, true)}
              onDragLeave={(event) => drag(event, false)}
              onDrop={(event) => {
                drag(event, false)
                void upload(event.dataTransfer?.files[0])
              }}
              style={{
                padding: "12px 0",
                outline: over() ? "2px dashed currentColor" : "none",
                "outline-offset": "4px",
                "border-radius": "6px",
              }}
            >
              {/* Before the row: the app draws a divider under a row that is not last. */}
              <input
                ref={picker}
                type="file"
                accept={kind === "skill" ? ".zip,.skill,.md" : ".zip,.ts,.js"}
                style={{ display: "none" }}
                onChange={(event) => {
                  const file = event.currentTarget.files?.[0]
                  // Cleared so choosing the same file again still fires a change.
                  event.currentTarget.value = ""
                  void upload(file)
                }}
              />
              <ui.SettingsRow
                id={`upload-${kind}`}
                title={ctx.t(over() ? "upload.over" : `${kind}.drop`)}
                description={ctx.t(`${kind}.hint`)}
              >
                <ui.Button variant="contrast" icon="cloud-upload" busy={busy()} onClick={() => picker.click()}>
                  {ctx.t("upload.button")}
                </ui.Button>
              </ui.SettingsRow>
            </div>
          </ui.SettingsSection>

          <ui.SettingsSection
            title={ctx.t(`${kind}.installed`)}
            footer={
              <ui.Button
                variant="ghost"
                icon="folder"
                onClick={() => void api.openFolder().catch((cause) => fail(ctx.t("installed.failed"), cause))}
              >
                {ctx.t("installed.open")}
              </ui.Button>
            }
          >
            <Show
              when={!installed.error}
              fallback={<ui.SettingsRow title={ctx.t("installed.failed")} description={messageOf(installed.error)} />}
            >
              <For each={installed.latest ?? []} fallback={<ui.SettingsRow title={ctx.t(`${kind}.empty`)} />}>
                {(item) => (
                  <ui.SettingsRow
                    title={item.name}
                    description={
                      item.error
                        ? ctx.t("plugin.notRunning", { error: item.error.slice(0, 200) })
                        : item.description.slice(0, 200)
                    }
                  >
                    <ui.Button variant="danger" size="small" onClick={() => void removeItem(item)}>
                      {ctx.t("remove.button")}
                    </ui.Button>
                  </ui.SettingsRow>
                )}
              </For>
            </Show>
          </ui.SettingsSection>
        </ui.SettingsLayout>
      )
    }

    for (const kind of ["skill", "plugin"] as const) {
      ctx.add(SettingsPage, {
        id: `${kind}-upload`,
        icon: kind === "skill" ? "cloud-upload" : "puzzle",
        get title() {
          return ctx.t(`${kind}.title`)
        },
        get entries() {
          return [{ id: `upload-${kind}`, title: ctx.t(`${kind}.title`), keywords: `${kind} upload install add zip` }]
        },
        render: () => <Page kind={kind} />,
      })
    }
  },
})
