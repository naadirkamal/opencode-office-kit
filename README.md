# OpenCode Office Kit

One setup file that adds [OpenCode](https://opencode.ai) to **Word, Excel, PowerPoint and Chrome** on Windows.

**[Download the setup](../../releases)**

![The setup window](docs/setup.png)

> **Beta:** this setup has not been tried on many computers yet. Please report problems under [Issues](../../issues).
>
> This is an unofficial project. It is not made or supported by OpenCode, Microsoft or Google.

## What you get

| Part | What it does |
| --- | --- |
| **OpenCode app** | Installed from its maker if you do not have it |
| **Panel in Word, Excel and PowerPoint** | Chat beside your file. Changes are shown first and made only when you press **Apply** |
| **Office tools** | OpenCode can create and edit `.docx`, `.xlsx` and `.pptx` files in `Documents\OpenCode Office` |
| **Chrome control** | OpenCode can use your Chrome, through the [browse](https://github.com/anomalyco/browse) extension |
| **Side panel in Chrome and Edge** | Chat about the page you are reading |
| **Upload Skill, Upload Plugin** | Two new pages in OpenCode's Settings |
| **OpenCode Chat** | A small chat window in the Start menu |

## Install

You need 64-bit Windows 10 or 11, the desktop version of Microsoft Office, and internet. You do not need an
administrator password, Python or Node.js.

1. Download `OpenCode-Office-Kit-Setup.exe` from [Releases](../../releases).
2. Close Word, Excel and PowerPoint, then open the file.
3. Windows may say **"Windows protected your PC"**, because this setup has no paid signing certificate. If you
   downloaded it from this page, press **More info**, then **Run anyway**.
4. Press **Install**. It downloads up to 350 MB.
5. When the Chrome Web Store opens, press **Add to Chrome**.
6. Follow the last page to add the side panel. Chrome does not let any setup do this step for you:
   1. Open `chrome://extensions` and turn on **Developer mode**.
   2. Press **Load unpacked** and choose `OpenCodeKit\browser\extension` in your user folder.
7. Open OpenCode once and wait until it has loaded.

Then open Word, Excel or PowerPoint and press **OpenCode chat** on the **Home** tab.

## Which AI does it use?

The panels start with **Auto (free models)**. These work without an account but have a usage limit. To use another
model, connect its provider in OpenCode under **Settings > Providers**, then choose it in the panel.

## Privacy

- What you choose under **Send to AI** goes to the provider of the model you use. Free models may have their own rules
  about using that data, so do not send them confidential files.
- Chats are kept in OpenCode's history on your computer.
- The kit itself collects nothing.

## If something does not work

| Problem | Try this |
| --- | --- |
| No **OpenCode** button in Word | Close all Office windows and reopen. Then check **File > Options > Add-ins > COM Add-ins > Go** |
| "The OpenCode desktop app's CLI was not found" | Open the OpenCode app once, then try again |
| "No free model is available right now" | Wait for the limit to reset, or connect a provider in OpenCode |
| A part was not installed | Run the setup again. Details are in `OpenCodeKit\setup.log` in your user folder |

## Remove

Open **Windows Settings > Apps**, find **OpenCode Office Kit** and press **Uninstall**. Then remove **OpenCode Side
Panel** on Chrome's Extensions page. OpenCode, the browse tool and your documents stay. To remove browse too, run
`browse uninstall`.

## What the setup changes

Everything is for the current user only.

- `%USERPROFILE%\OpenCodeKit`: the panels, the Office tools and a private copy of Python
- `%USERPROFILE%\.config\opencode`: three entries in `opencode.json`, and the upload pages under `plugins`. Your old
  settings are copied to `opencode.json.before-office-kit`
- `HKEY_CURRENT_USER`: the Office add-in, the side panel's connection and the uninstall entry

It downloads OpenCode and [uv](https://github.com/astral-sh/uv) from GitHub, browse from opencode.ai, and the Office
tools from PyPI. OpenCode's signature and uv's checksum are checked before they run.

## Build it yourself

On a computer with Microsoft Office:

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

The result is `dist\OpenCode-Office-Kit-Setup.exe`. To try a build in a folder of its own, run
`OpenCode-Office-Kit-Setup.exe /test:C:\some\folder`, and add `/uninstall` to clean up.

The upload pages are already built. To change them, run `npm install`, `npm test` and `npm run build` in
`src\upload-pages`.

## License

[MIT](LICENSE). The programs the setup downloads have their own licenses.
