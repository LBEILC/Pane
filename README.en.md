<p align="center">
<a href="https://github.com/LBEILC/Pane/releases/latest"><picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/hero-dark.jpg">
  <img src="docs/images/hero-light.jpg" alt="Pane: a frosted-glass productivity tool for Windows 11 — launcher, app library, clipboard, screenshot, mouse gestures, super panel, AI, translation, memos, word splitter, file dialog jump, batch rename, power timer, and Pane Cloud sync across PCs, the web and iPhone" width="100%">
</picture></a>
</p>

<p align="center">
  <a href="https://github.com/LBEILC/Pane/releases/latest"><img src="https://img.shields.io/github/v/release/LBEILC/Pane?style=flat-square&color=5874c9&label=release" alt="Latest release"></a>
  <img src="https://img.shields.io/badge/Windows%20x64-11%20recommended%20%C2%B7%2010%20experimental-5874c9?style=flat-square" alt="Windows x64: Windows 11 recommended, Windows 10 experimental">
  <img src="https://img.shields.io/badge/UI-%E7%AE%80%E4%BD%93%20%C2%B7%20%E7%B9%81%E9%AB%94-5874c9?style=flat-square" alt="UI: Simplified and Traditional Chinese">
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-GPL--3.0-5874c9?style=flat-square" alt="License GPL-3.0"></a>
  <a href="https://qm.qq.com/q/x1BlWfEO2e"><img src="https://img.shields.io/badge/QQ%20group-1131911368-5874c9?style=flat-square" alt="QQ group 1131911368"></a>
</p>

<p align="center">
  <a href="https://github.com/LBEILC/Pane/releases/latest"><b>Download</b></a> ·
  <a href="#capabilities">Capabilities</a> ·
  <a href="#pane-cloud">Pane Cloud</a> ·
  <a href="#install">Install</a> ·
  <a href="#privacy">Privacy</a> ·
  <a href="#community">Community</a> ·
  <a href="https://pane.lubeiluchen.com">Website</a> ·
  <a href="README.md">简体中文</a>
</p>

<p align="center">
  A small resident app that brings a launcher, an app library, clipboard history, screenshots and mouse gestures together<br>
  in one frosted-glass interface — large corners, thin highlight edges, soft shadows, following the system light / dark theme.<br>
  Only the features you actually use, with a low resident footprint.
</p>

> [!NOTE]
> The interface is available in Simplified and Traditional Chinese only. The screenshots below are in Chinese.

<br>

<p><a name="capabilities"></a><picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/section-features-dark.png">
  <img src="docs/images/section-features-light.png" alt="01 / CAPABILITIES: fourteen capabilities, enable what you need" width="100%">
</picture></p>

Each block is a *capability* you can turn on or off in **Settings → Capabilities**. A disabled capability registers no hotkeys, installs no hooks, and its settings disappear from the sidebar.

Every global hotkey can be changed or cleared in **Settings → Hotkeys**. Besides key combinations and double-taps such as `Ctrl` `Ctrl`, a hotkey can be a single `F1`–`F11` / `F13`–`F24` key, or the middle or side mouse buttons. With “Replace the Start menu with Pane” turned on, pressing `Win` alone or clicking the Start button opens the launcher or the app library; `Win` key combinations are unaffected.

| | Capability | What it does | Default |
|:-:|---|---|---|
| <img src="docs/images/icons/search.svg" width="22" alt=""> | [Launcher](#launcher) | Search apps and files, calculate, run system commands, search the web, translate or ask AI about any text | `Alt+Space` |
| <img src="docs/images/icons/app.svg" width="22" alt=""> | [App library](#app-library) | Browse every app A–Z and organize them into folders by dragging; Pane's own features live here too | `Ctrl+Alt+Space`, or `Win` alone |
| <img src="docs/images/icons/clipboard.svg" width="22" alt=""> | [Clipboard](#clipboard) | Keeps copied text, images and files; search and paste again | `Alt+V`, can replace `Win+V` |
| <img src="docs/images/icons/scissors.svg" width="22" alt=""> | [Screenshot](#screenshot) | Freeze the screen, capture a region or snap to a window, annotate, copy, save or pin on screen; scrolling capture, screen recording, text extraction | `Ctrl+F1` |
| <img src="docs/images/icons/gesture.svg" width="22" alt=""> | [Mouse gestures](#mouse-gestures) | Hold the right button and draw directions to send shortcuts or manage windows | Right-drag |
| <img src="docs/images/icons/pointer.svg" width="22" alt=""> | [Super panel](#super-panel) | Act on selected text or files in place; content changes with the scene, and each scene's actions can be customized | Long-press mouse Back button |
| <img src="docs/images/icons/ai.svg" width="22" alt=""> | [AI](#ai) | Ask, polish, recognize text in images — with Pane Cloud AI, your own API key or a ChatGPT account | In launcher, clipboard, super panel |
| <img src="docs/images/icons/translate.svg" width="22" alt=""> | [Translation](#translation) | A translation window, plus translation in the launcher, super panel, screenshots and pinned images; AI or online translation services | `fy <text>` in launcher |
| <img src="docs/images/icons/memo.svg" width="22" alt=""> | [Memos](#memos) | Quick notes; the first line is the title; tags and Markdown preview | `bw <text>` in launcher |
| <img src="docs/images/icons/agent.svg" width="22" alt=""> | [Agent access](#agent-access) | Let AI tools on your PC read your clipboard and memos, and use API keys kept in the key vault (off by default) | Run `pane` in a terminal |
| <img src="docs/images/icons/words.svg" width="22" alt=""> | [Word splitter](#more-tools) | Split text into word chips, pick a few and copy | `Ctrl+B` on a clipboard text item |
| <img src="docs/images/icons/folder.svg" width="22" alt=""> | [File dialog jump](#more-tools) | Jump an Open / Save As dialog to a folder already open in Explorer | `Ctrl+G` |
| <img src="docs/images/icons/pencil.svg" width="22" alt=""> | [Batch rename](#more-tools) | Replace text, add numbers, change extensions — preview first, then run | Type “重命名” in launcher |
| <img src="docs/images/icons/timer.svg" width="22" alt=""> | [Power timer](#more-tools) | Shut down, restart or sleep at a set time, with a one-minute warning | Type “30分钟后关机” in launcher |
| <img src="docs/images/icons/cloud.svg" width="22" alt=""> | [Pane Cloud](#pane-cloud) | Optional end-to-end encrypted sync of clipboard, memos and settings across PCs, the web and iPhone; members can use Pane Cloud AI | Settings → Account |

### Launcher

`Alt+Space` by default; change it in **Settings → Launcher**, or open it by pressing `Win` alone.

<p align="center"><picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/feat-launcher-dark.jpg">
  <img src="docs/images/feat-launcher-light.jpg" alt="Launcher: searching files, with an action row for the typed text" width="100%">
</picture></p>

- **Apps**: pinyin and initials (`wx` → WeChat); multiple entries of the same program show once; your picks are remembered and ranked as “Best match” next time
- **Portable software**: programs outside the Start menu can be dropped into settings, found by scanning a folder, or remembered after Pane opens them once
- **Home**: recent and pinned apps; press `Ctrl+K` on an app to pin it, give it a shortcut or always run it as administrator
- **Other results**: calculations, system commands (lock, sleep, Device Manager, Control Panel items…), frequent files and folders, web-search keywords; URLs and file paths open directly
- **Power**: searching for shut down, restart, lock and the like lists lock, sleep, restart, shut down, sign out and the power timer in one row; actions that run immediately need `Enter` twice to prevent accidents
- **Any text** gets an action row: translate, ask AI, search files, AI presets, web search; hold `Alt` to show numbers and press `Alt+number` to trigger; `Ctrl+number` opens the first 9 results
- Open it within a few seconds of copying and the copied content comes along as an attachment, ready for AI, image recognition or batch rename

Press `Tab` in the launcher to open three windows that stay open when they lose focus:

<p align="center"><picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/feat-files-dark.jpg">
  <img src="docs/images/feat-files-light.jpg" alt="File window: categories on the left, results in the middle, preview on the right" width="100%">
</picture></p>

- **Files**: file search powered by [Everything](https://www.voidtools.com/), sorted by relevance or date, with categories, preview and drag-out
- **Translation**: translates as you type — Chinese into English, anything else into your chosen language (services: see [Translation](#translation))
- **AI chat**: multi-turn conversation with model switching; nothing is kept after closing

### App library

`Ctrl+Alt+Space` by default; also opens from the tray menu, from the launcher (type “应用库”), or by pressing `Win` alone (set in **Settings → Hotkeys**).

<p align="center"><picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/feat-app-library-dark.jpg">
  <img src="docs/images/feat-app-library-light.jpg" alt="App library: apps and folders grouped by letter, with an A–Z index on the right" width="100%">
</picture></p>

- **Two arrangements**: *By letter* groups apps by initial (pinyin for Chinese names) with an A–Z index on the right — click to jump, hold and drag to scrub; *Custom* keeps the order you drag them into
- **Folders**: drag one app onto another and pause to make a folder, drop onto a folder to add, drag out of an open folder to remove; a folder with only one app left dissolves itself. Apps installed as a suite (such as Office or Visual Studio) go into a folder named after their Start menu folder
- **Pane's own features** — clipboard, screenshot, memos, power timer and more — sit in a “Pane” folder and, like apps, can be pinned to the launcher home or given a shortcut
- Right-click or `Ctrl+K`: run as administrator, pin to launcher home, move to folder, hide from the app library, open file location, uninstall; hidden apps still show up in launcher search
- Shortcuts along the bottom: Pane account, settings and File Explorer, plus sleep, restart and shut down (click twice to confirm)
- Shares the app index with the launcher, including pinyin and initials search

### Clipboard

`Alt+V` by default; can replace the system `Win+V` with one click (the system setting is restored when you turn it off).

<p align="center"><picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/feat-clipboard-dark.jpg">
  <img src="docs/images/feat-clipboard-light.jpg" alt="Clipboard history with pinned items, today's items, images and links" width="100%">
</picture></p>

- Records text, images and file lists; search, pin, tag and filter by type; `Shift+Enter` pastes as plain text
- Opens without stealing focus and pastes back into the original input; can be pinned so it stays open after pasting; `Ctrl+C` copies the selected item without pasting
- Duplicates are merged: by default only consecutive duplicates; with “Entire history” selected in clipboard settings, copying something already in the history merges it into the original item and moves it to the top, keeping its pin and tags
- Drag an item straight into a web upload area, chat window or File Explorer; images are handed over as files
- Drag the left or right edge to resize; double-click the edge to restore the default width
- Image items are pasted as files or saved in their original format (PNG, JPG, GIF, WebP)
- Send items to AI to translate or summarize, press `Ctrl+B` to recognize an image or split text, or save as a memo
- Honors the “exclude from history” marker of password managers and similar programs; specific programs can be excluded too

### Screenshot

`Ctrl+F1` by default; also from the tray menu, the launcher (type “截图” or `jt`), gestures and the super panel.

<p align="center"><picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/feat-screenshot-dark.jpg">
  <img src="docs/images/feat-screenshot-light.jpg" alt="Screenshot with rectangle, arrow, text, numbered and highlighter annotations, plus the toolbar and color and size options" width="100%">
</picture></p>

- **Freeze, then select**: all monitors freeze the moment you press the hotkey; hover snaps to windows and controls, click to select, drag to capture a region, double-click to copy; the magnifier shows pixels and color values, press `C` to copy the color
- **Annotate and extract text**: rectangle, ellipse, arrow, pen, highlighter, text, numbers, mosaic; shapes stay editable (move, color, size), `Ctrl+Z` / `Ctrl+Y` to undo and redo; a separate “Extract text” (an optional high-accuracy offline model can be downloaded on demand without enlarging the base installer); after selecting a region, press `Shift+C` to recognize and copy the text directly, or set a dedicated hotkey that extracts text as soon as you release the selection
- **Finish, scroll and record**: `Enter` copies, `Ctrl+S` saves (to “Pictures\Pane 截图” by default), `F3` or a middle click inside the selection pins it on screen, or recognize it right away; 4-way scrolling capture and lightweight screen recording (with system audio and microphone)
- **Delayed capture**: select the region first, then choose a 3 / 5 / 10-second countdown; the desktop stays usable during the countdown, and the selection comes back when it ends
- **In-place translation**: foreign text in screenshots and pinned images can be replaced with a translation laid out in place, with original / translated toggle, side-by-side reading and copying the translated image (see [Translation](#translation))
- **Pinned images**: topmost windows — drag to move, scroll to zoom, right-click for opacity; pin as many as you like

### Mouse gestures

- Hold the right button and draw in eight directions, chaining several strokes; while holding the right button, the wheel and the left or middle button can trigger actions too (for example, hold right and scroll to switch tabs)
- Actions: send shortcuts or key sequences, web-search selected text, run commands, window actions, volume, task switching, screenshot, open programs or URLs
- Per-program rules: add rules for a specific program or disable gestures there
- Releasing the right button without moving is a normal right-click; pause / resume gestures: `Ctrl+Alt+Shift+W`
- Imports WGestures 1 and WGestures 2 (`.wg28bw`) configs in one click

Comes with this set, editable in **Settings → Mouse gestures**:

| Gesture (hold right button) | Action | Shortcut |
|---|---|---|
| ← | Back | `Alt+←` |
| → | Forward | `Alt+→` |
| ↑ | Scroll to top | `Home` |
| ↓ | Scroll to bottom | `End` |
| ↓ → | Close tab | `Ctrl+W` |
| ← ↑ | Reopen closed tab | `Ctrl+Shift+T` |
| Wheel up / down (no stroke) | Previous / next tab | `Ctrl+Shift+Tab` / `Ctrl+Tab` |

### Super panel

**Long-press** the mouse Back button to open it; the content depends on the scene. A **short press** still goes back / forward, and full-screen programs are left alone.

<p align="center"><picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/feat-super-dark.jpg">
  <img src="docs/images/feat-super-light.jpg" alt="Super panel: selected English text translated into Chinese automatically" width="100%">
</picture></p>

- **Selected text**: translate, summarize, polish, explain, web search, copy; results can replace the original text; optional automatic translation of foreign text
- **Selected files**: batch rename and other file actions
- **In an Open / Save As dialog**: folders open in Explorer and recent folders, jump with a number key
- **Nothing selected**: favourite apps plus a few tools — clipboard, screenshot, memos, file search, launcher; no limit on favourite apps — beyond 8 they are paged, flip with the wheel, the page dots or the arrow keys
- **Customize**: in **Settings → Super panel**, arrange the actions for selected text, selected files and the favourites panel, and disable the panel or add dedicated actions per program; actions can use PNG, JPEG, BMP or ICO icons, or run PowerShell and batch scripts directly with the selection passed in
- The trigger can also be a long press of the middle button

### AI

Optional; everything else works without it. Choose a service in **Settings → AI**:

- **Pane Cloud AI**: for Pane Cloud members, no API key needed. Monthly members get 100 points a month and yearly members 150 points a month (built-in lightweight models only, reset each month); lifetime members get a one-time 4,000 points
- **Custom API**: DeepSeek, Qwen, Zhipu GLM and OpenAI are built in — just enter a key; add any number of custom providers (OpenAI-compatible or Anthropic API format), each remembering its own model and key; or sign in with a ChatGPT account, no API key needed

<p align="center"><picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/feat-ocr-dark.jpg">
  <img src="docs/images/feat-ocr-light.jpg" alt="Image recognition window: the captured image on the left, the recognized text on the right, with actions and an input box below" width="100%">
</picture></p>

**Image recognition**: press `Ctrl+B` on a clipboard image, choose “识别图片” in the launcher after copying an image, or recognize a screenshot right away — the AI service you chose extracts text, describes the image and answers follow-up questions; save frequent prompts as your own buttons (requires a vision-capable model).

Proxy and reasoning effort are configurable. Content is sent only when you trigger it; keys and sign-in data are encrypted on your PC with Windows Data Protection. With Pane Cloud AI, the server records only usage and billing, not your questions or answers.

### Translation

Translation is a capability of its own and works without AI. Choose a service in **Settings → Translation**:

- **AI**: uses the service from the AI settings, with its own choice of translation model
- **Online translation**: Azure Translator, Youdao, DeepL or LibreTranslate — enter the provider's key, no AI service needed; a LibreTranslate server on your own PC keeps text on the PC

Use it by typing `fy <text>` in the launcher or opening the translation window with `Tab`; translating selected text in the super panel, optionally automatically for foreign text; and in screenshots and pinned images, where text is recognized locally and replaced with the translation in place. Online translation sends only the text to translate — images are never uploaded.

### Memos

Jot down text; the first line is the title and changes save automatically. Each memo is a `.md` file that other editors can open.

<p align="center"><picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/feat-memo-dark.jpg">
  <img src="docs/images/feat-memo-light.jpg" alt="Memos: a tag-filtered list on the left, a Markdown preview with to-do checkboxes on the right" width="100%">
</picture></p>

- “Open memos” and “New memo” can each have a hotkey; type `bw <text>` in the launcher to save one directly, and memos show up in launcher search
- Change the storage folder in **Settings → Memos**, for example to a synced drive or a notes vault; files are copied and verified first, and the originals are deleted only after everything succeeds
- Tags (`Ctrl+T`): reuse clipboard tags, filter with `#tag` in the search box
- Simple Markdown preview (`Ctrl+E`) with to-do checkboxes; pin frequent memos to the top
- Clipboard text items and the word splitter can “save as memo”; with Pane Cloud they sync to other PCs, the web and iPhone

### Agent access

Lets AI tools that can run commands, such as Claude Code and Codex, work with what's in Pane through the `pane` command. Off by default; turn it on in **Settings → Capabilities**.

- **Getting started**: copy the skill in the **Agent access** section of Settings, then put it in your AI tool's skills folder or paste it into the chat; the tool runs `pane guide` to learn the rest
- **Clipboard**: list and search the full history and read the screenshot you just took; detected API keys and tokens show only their type and first and last few characters, never the full value, when read or searched
- **Memos**: list, search, create and append; existing text can't be rewritten or deleted
- **Key vault**: keep API keys in Pane; when an AI tool runs a program with `pane secret run NAME -- program`, the key is passed as an environment variable and masked wherever it appears verbatim in the output; a key you just copied can be saved directly
- **Ask before use**: can be set per key; Pane asks each time, and you choose allow once, always allow or deny
- **Call log**: which program used what, and when; kept for 90 days, and you can clear it at any time

Once it's on, any program on your PC that can run `pane` can read your clipboard history and memos, and can obtain keys set to direct use. Masking only prevents accidental display; it can't stop a program from deliberately obtaining a key, so set important keys to ask before use. Whatever an AI tool reads is sent by that tool to its own model service. Keys are stored encrypted on this PC and are never synced or exported.

### More tools

- **Word splitter**: press `Ctrl+B` on a clipboard text item to split it into word chips; click or drag to pick some, then copy, search or save as a memo
- **JSON tool** (off by default): press `Ctrl+B` on a clipboard item that looks like JSON, or type `json` in the launcher, to format, validate or minify it locally and convert escapes and Unicode sequences; errors show the reason, line and column
- **File dialog jump**: in any program's Open / Save As dialog, `Ctrl+G` jumps to the folder currently open in Explorer, `Ctrl+Shift+G` picks from open and recent folders; can also jump automatically when a dialog opens. Besides Explorer, windows, tabs and dual panes of the Arke file manager are supported
- **Batch rename**: type “重命名” in the launcher, use the attachment action on copied files, or open it from the super panel with files selected; stack rules such as replace text, add numbers, change case and extension, review the highlighted changes in the preview, then run — and undo if needed
- **Power timer**: type `30分钟后关机`, `1.5小时后重启` or `23:30 睡眠` in the launcher (`gj` and `shutdown` work too); a warning one minute before lets you cancel or postpone, and the tray menu shows and cancels it as well

<br>

<p><a name="pane-cloud"></a><picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/section-cloud-dark.png">
  <img src="docs/images/section-cloud-light.png" alt="02 / PANE CLOUD: PCs · web · iPhone, end-to-end encrypted" width="100%">
</picture></p>

**Pane Cloud** is an optional paid service that syncs settings, usage history, clipboard (including LAN direct file transfer and cloud relay) and memos between your PCs — copied text and images appear on another device within seconds; members can also use [Pane Cloud AI](#ai) without any setup. Every local feature works without signing in, and you can also sync settings, usage history and memos free of charge via a local cloud-drive folder or WebDAV server with end-to-end encryption, in **Settings → Data → Sync**, without an account.

<p align="center"><picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/sync-dark.jpg">
  <img src="docs/images/sync-light.jpg" alt="Pane Cloud on the web and on iPhone: clipboard items labelled with the device they came from" width="100%">
</picture></p>

| | |
|---|---|
| **End-to-end encryption** | Content is encrypted on your device with a key derived from your password before upload; the server stores only ciphertext and never gets your password, so it cannot decrypt your data |
| **Web app** | Sign in at [pane.lubeiluchen.com/app/](https://pane.lubeiluchen.com/app/) to view and copy your clipboard, edit memos, manage tags and send text or images to your PC; can be added to your phone's home screen |
| **iPhone** | A TestFlight beta is coming soon: view and copy your PC clipboard and memos, and send text or images to your PC from the share sheet or Shortcuts |
| **Device labels** | Every clipboard item shows which PC, phone or web session it came from |
| **Servers** | In Hong Kong, with optimized routes from mainland China; the server sees only email, nickname, avatar, subscription, device names, and the size and time of each record |

To turn it on: sign in at **Settings → Account**, then enable **Settings → Data → Sync**; clipboard sync has its own switch and is off by default. Pricing, trial and FAQ: [website](https://pane.lubeiluchen.com/pricing.html); data handling: [privacy policy](https://pane.lubeiluchen.com/legal.html?doc=privacy).

<br>

<p><a name="install"></a><picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/section-install-dark.png">
  <img src="docs/images/section-install-light.png" alt="03 / INSTALL: no admin rights needed, automatic updates" width="100%">
</picture></p>

| | |
|---|---|
| **System** | **Windows 11 x64 recommended** for the full frosted-glass look and screenshot experience. **Windows 10 2004 (build 19041) or later x64 is supported experimentally**: Pane switches to solid light / dark window backgrounds and GDI screenshots. It has not been verified item by item on real Windows 10 machines and Windows 11 comes first — [feedback](#community) is welcome |
| **Download** | From [Releases](https://github.com/LBEILC/Pane/releases/latest), get the **installer** `Pane-Setup-<version>.exe` (recommended) or the **portable build** `Pane-Portable-<version>.zip`; not “Source code” |
| **Install** | The installer installs per user to `%LOCALAPPDATA%\Programs\Pane` without admin rights; settings, clipboard history and gesture configs live in `%APPDATA%\Pane`. Unzip the portable build into a folder of its own; all data stays in a `data` folder next to the program, so it can live on a USB drive |
| **Update** | New versions download in the background and **Settings → About** shows what's new; click to restart and update, or install on next launch, or turn automatic updates off. Update source: GitHub, Mirror酱 or Pane Cloud. The portable build does not update itself and points you to the download instead |
| **Uninstall** | Installer: uninstall from “Installed apps” in Windows Settings. Portable: delete the folder |

> [!WARNING]
> The installer is not code-signed. If SmartScreen shows “Windows protected your PC”, click **More info → Run anyway**.

**Optional dependencies**

- File search needs [Everything](https://www.voidtools.com/) 1.4 or later running
- The default UI font is [MiSans](https://hyperos.mi.com/font): the official installer and portable build bundle a common-character subset, so Simplified Chinese systems without MiSans display it directly; a full MiSans VF installed on your PC takes precedence. Any installed font can be chosen in **Settings → General → Font**; builds from source use system fonts
- AI needs a Pane Cloud membership, your own API key or a ChatGPT account; online translation needs a key from the chosen provider

**Coming from other tools**

- **WGestures**: **Settings → Mouse gestures → Import from WGestures** previews and then replaces the whole set; while both run, Pane's gestures stay off
- **uTools and other tools using `Alt+Space`**: change their hotkey, or pick another one for Pane in **Settings → Launcher**
- Turn off capabilities you don't need in **Settings → Capabilities** to avoid conflicts with other tools

<br>

<p><a name="privacy"></a><picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/section-privacy-dark.png">
  <img src="docs/images/section-privacy-light.png" alt="04 / PRIVACY: every local feature works without signing in" width="100%">
</picture></p>

- **Every local feature works without signing in**; without an account all data stays on your PC, and Pane collects no usage statistics
- Clipboard history and screenshots stay on your PC; content marked “exclude from history” and programs you exclude are never recorded
- With [Agent access](#agent-access) on (off by default), AI tools on your PC can read your clipboard history and memos; the key vault and call log stay on this PC
- Pane goes online only to:
  - check for updates: GitHub, or Mirror酱 / Pane Cloud if you choose them
  - use AI, translation and image recognition: the services you chose
  - fetch search suggestions for web-search keywords (such as “bd 天气”) from that site (can be turned off); ordinary typing stays offline
  - sync, if you sign in to Pane Cloud and turn it on: see [Pane Cloud](#pane-cloud)

Files, app lists and clipboard contents in the screenshots are demo data.

<br>

<p><a name="community"></a><picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/section-community-dark.png">
  <img src="docs/images/section-community-light.png" alt="05 / COMMUNITY: QQ group · Issues · build from source" width="100%">
</picture></p>

- **QQ group “Pane官方交流群”: [1131911368](https://qm.qq.com/q/x1BlWfEO2e)** (the link joins directly) — questions, ideas or just curiosity are all welcome
- Bugs and feature requests that need follow-up can also go to [Issues](https://github.com/LBEILC/Pane/issues); report security issues as described in [SECURITY.md](SECURITY.md)

### Build from source

Requires Windows 11, the .NET 10 SDK and Visual Studio 2022 with the “Desktop development with C++” workload (for the native hook layer). Full steps and testing: [building from source](docs/dev/building.md) (in Chinese).

```powershell
# Development build (JIT), output in src/Pane.App/bin/jit
powershell -ExecutionPolicy Bypass -File src/Pane.App/scripts/build.ps1 -Mode jit

# Installer (NativeAOT), output in dist/
powershell -ExecutionPolicy Bypass -File scripts/package.ps1
```

Code layout: `src/Pane.App` (WinUI 3 UI and services, one module per capability), `src/Pane.Gestures` (gesture recognition), `src/Pane.Native` (C++ mouse hook, selection reading, screenshots, Everything queries), `src/Pane.Setup` (installer shell), `tests/`.

Contributor docs (in Chinese):

- [Architecture](docs/dev/architecture.md): layers, what each folder holds, the native layer's C ABI
- [Building from source](docs/dev/building.md): environment, JIT / NativeAOT builds, running and testing
- [Adding a capability](docs/dev/adding-module.md): add a new module following the existing ones
- [Component library](docs/components/index.html): every UI component with its purpose and WinUI counterpart (a static page; open it directly after cloning)

### License

[GPL-3.0](LICENSE), with an additional Section 7 permission allowing distribution together with the Windows App SDK, VC++ runtime, .NET runtime and WebView2 SDK ([LICENSE-EXCEPTION.md](LICENSE-EXCEPTION.md)). Third-party components and their licenses: [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md); icons from [Lucide](https://lucide.dev) (ISC).

The MiSans common-character subset shipped in the official installer and portable build is © Xiaomi Inc., included under the Xiaomi MiSans Font IP License Agreement as `ThirdParty\MiSans-LICENSE.pdf` and `MiSans-NOTICE.txt` in the install folder; the font files are not in this repository and are not licensed under GPL-3.0.

The visual style is inspired by MyDockFinder; interactions draw on uTools, WGestures, TieZ and PixPin (interaction only, no code from them).
