import { Schema } from "effect"
import { Ipc } from "@opencode/plugin/gui"

const Upload = { filename: Schema.String, base64: Schema.String }

// Skills and plugins upload the same way, so one page serves both.
const methods = {
  inspect: {
    input: Schema.Struct(Upload),
    output: Schema.Array(
      Schema.Struct({
        id: Schema.String,
        name: Schema.String,
        description: Schema.String,
        scripts: Schema.Number,
        exists: Schema.Boolean,
        dependencies: Schema.Array(Schema.String),
      }),
    ),
  },
  install: { input: Schema.Struct({ ...Upload, replace: Schema.Boolean }) },
  list: {
    output: Schema.Array(
      Schema.Struct({ id: Schema.String, name: Schema.String, description: Schema.String, path: Schema.String }),
    ),
  },
  remove: { input: Schema.String },
  openFolder: {},
}

/** What the settings pages ask the main process to do; only main can touch the disk. */
export const Skills = Ipc.define({ id: "opencode-skill-upload.skills", methods })
export const Plugins = Ipc.define({ id: "opencode-skill-upload.plugins", methods })
