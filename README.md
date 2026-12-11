# SaltLauncher

A small dark Windows app you can keep in the corner of your desktop to monitor the
[basalt](https://github.com/... ) inference server — decode speed, token usage, status —
and to launch Claude Code against it. It starts `basalt.exe serve <model> ...` with
selectable options (Advanced window), shows a live dashboard, and opens an interactive
`claude --model <name>` terminal pointed at the server.

The main window stays on top (`TopMost`) and remembers where you put it, so it can live in
a screen corner. There is **no log view** — stdout/stderr are parsed for the dashboard
figures and one muted footer line mirrors the newest non-error server line; error lines are
buffered silently and surfaced only if basalt exits unexpectedly with a non-zero code.
Startup failures (missing exe/model, start exception) also use message boxes.

## Main window (dark dashboard)

![SaltLauncher main window — dark dashboard](images/dashboard.png)

Styled after the basalt server's own dashboard: tracked small-caps captions, hairline
rules between blocks, an oversized cream hero figure and a monospace footer line — set in
Geist / Geist Mono, the two faces the basalt dashboard itself uses (embedded as static TTF
instances; see Build below).

- **✳ SaltLauncher · status** — a drawn eight-spoke asterisk beside the title; the status
  word, top right, always paired with its colour: `starting…` (amber) → `ready · idle`
  (green) → `generating` (orange, a live line within the last 15s) → `stopped` /
  `exited (N)` (red on a non-zero exit).
- **Model name + Start / Stop basalt** — the selected basalt model's file name, with a
  rounded outlined toggle riding beside it (green **Start basalt** / red **Stop basalt**),
  left-packed like the basalt dashboard's Unload pill. **Stop** kills the whole
  process tree (`taskkill /T /F`) — basalt.exe spawns the Python server, which spawns the
  engine, so a plain kill would orphan the engine holding the GPU.
- A hairline rule separates the header block from the dashboard.
- **DECODE** — tracked section caption over the hero.
- **Hero figure** — the current total decode throughput as one oversized cream number
  (`357.8` `tok/s`, 48pt), from the `[server] live ... total Nt/s` line. With no live
  throughput it reads `—` in secondary ink rather than an oversized zero.
- **1 slot · busy** — slot count and busy/idle state in steel blue, with uptime
  (`up HH:MM:SS`) at the right.
- **Throughput sparkline** — a single-series orange line of recent total t/s with a
  visible area wash and a clean rounded axis ceiling labelled at the top right; it drops
  to idle between requests.
- **PREFILL last request** — grey tracked caption, blue *last request* sub-caption, and
  the prefill rate of the most recent completed request at the right.
- **used tokens · context · requests** — total generated tokens across completed (`done`)
  requests, the latest request's context usage, and the request count. The context figure
  is the newest `done` request's prompt size against the Advanced window's max-context
  (`87.9k / 153.6k`, compact `k` formatting), with a 3px fill bar under it that turns amber
  at 75% and red at 90% of the window; it reads `—` until the first request completes and
  resets between runs.
- **Launcher row, right of the hero** — the folder dropdown, a rounded dark field with a
  chevron over a custom-drawn list (folder glyphs, a RECENT caption, recent-folder history
  that filters live as you type, hover/keyboard selection with an accent bar — ↑ ↓ Enter
  Esc F4 — and the **…** browser), the orange rounded **Launch claude** button and
  **Advanced…** in one horizontal row in the empty space beside the decode figure,
  instead of full-width rows below.
  The claude model name is derived from the selected basalt model's file name — there is
  no separate model box. Launching while basalt is not running asks for confirmation.
  **Advanced…** opens the options window (below); the basalt controls are locked, with a
  note, while basalt is running — the claude launch options stay editable.
- A hairline rule separates the monitor block from the endpoint · footer chrome.
- **endpoint + open** — the `http://host:port/v1` URL once the server prints its ready line,
  with an **open** button (opens the stats page).
- **footer line · ♥** — one muted monospace line mirroring the newest non-error server
  line, basalt-dashboard style.

Settings persist to `%APPDATA%\SaltLauncher\settings.ini`, including the window position
and the claude launch options (the api key is stored as plain text).

## Advanced window (options)

![SaltLauncher Advanced window — options](images/advanced.png)

| Control | basalt flag | Default |
|---|---|---|
| basalt dir | exe path + cwd (server must run in the source tree) | `D:\ai\basalt` |
| model | `serve <model>` | `models\Qwen4-35B-A3B-NVFP4.basalt` (dropdown lists `models\**\*.basalt`) |
| max-context | `--max-context` | 153600 |
| kv | `--kv` | fp16 (int8, nvfp4, q4_0, k8v4, k8v5, fp8 also selectable) |
| ple-io | `--ple-io` | ram (direct also) |
| vision | `--vision` | dynamic (off, cpu also) |
| reasoning | `--reasoning-effort` | high (medium, low, none also selectable) |
| reason budget | `--reasoning-budget-tokens` | 32768 |
| think loop | `--thinking-loop-tokens` | 1024 |
| sampling | `--temperature` / `--top-p` / `--top-k` | 1.0 / 0.95 / 20 |
| host / port | `--host` / `--port` | 127.0.0.1 / 8080 |
| gpu / gpu-mode | `--gpu` / `--gpu-mode` | empty |
| --request-lines | `--request-lines` | off (basalt's default; checked adds the per-request summary line) |
| extra args | appended verbatim | empty |

The exact command line is previewed at the bottom of this window. Basalt options are
disabled while basalt is running.

The bottom section configures the **claude launch** — editable even while basalt is
running, since claude launches independently of the server:

| Control | claude launch | Default |
|---|---|---|
| api key | `ANTHROPIC_API_KEY` | empty — an empty field *clears* the variable, so a signed-in account key can't shadow the server |
| auth token | `ANTHROPIC_AUTH_TOKEN` | `basalt` (empty clears it) |
| autocompact window | `CLAUDE_CODE_AUTO_COMPACT_WINDOW` | empty — when blank the variable isn't set and claude keeps its own tuned default |
| max out tokens | `CLAUDE_CODE_MAX_OUTPUT_TOKENS` | empty — when blank the variable isn't set (claude defaults to 32000 for unrecognized models) |
| claude args | appended to `claude --model <name>` | empty |

## Launching Claude Code against the server

The **Folder** row + **Launch claude** opens an interactive terminal in the chosen project
folder running `claude --model <name>`, where `<name>` is the selected basalt model's file
name (extension stripped), pointed at the basalt server:

| env | value |
|---|---|
| `ANTHROPIC_BASE_URL` | `http://<host>:<port>` from the Advanced window (0.0.0.0 → 127.0.0.1) |
| `ANTHROPIC_AUTH_TOKEN` | `basalt` — the Advanced window's auth-token field (empty clears it) |
| `ANTHROPIC_API_KEY` | *(empty)* — the Advanced window's api-key field (empty clears it) |
| `CLAUDE_CODE_MAX_CONTEXT_TOKENS` | the Advanced window's max-context value (default 153600) |
| `CLAUDE_CODE_AUTO_COMPACT_WINDOW` | the Advanced window's autocompact-window field — set only when non-blank (e.g. `140k` to compact before the 153600 cap) |
| `CLAUDE_CODE_MAX_OUTPUT_TOKENS` | the Advanced window's max-out-tokens field — set only when non-blank |

Equivalent of:

```
set ANTHROPIC_BASE_URL=http://127.0.0.1:8080
set ANTHROPIC_AUTH_TOKEN=basalt
set ANTHROPIC_API_KEY=
set CLAUDE_CODE_MAX_CONTEXT_TOKENS=153600
claude --model Qwen4-35B-A3B-NVFP4
```

Folder and the recent-folder history persist with the rest of the settings. Start basalt
first, then hit **Launch claude**; the terminal stays open (`cmd /k`) for the interactive
session. If basalt is not running you'll be asked to confirm.

## Build

No .NET SDK needed — it compiles with the C# compiler that ships with Windows:

```
build.bat
```

produces `SaltLauncher.exe` (and `SaltLauncher-selftest.exe`, which runs the stdout-parser
tests: `SaltLauncher-selftest.exe --selftest`). Close a running SaltLauncher first — the
build can't overwrite a running exe.

The GUI build embeds `app-icon.ico` twice: as the Win32 icon resource (the icon Explorer
and the Start menu show for the exe) and as the managed resource `SaltLauncher.app-icon.ico`
that the window loads at startup, so the taskbar/window icon works even if the exe is moved
away from the .ico. The selftest build embeds neither — it has no window of its own.

The GUI build also embeds five Geist / Geist Mono TTF instances (`fonts\geist-*.ttf`) as
managed resources. At startup the app unpacks them to `%TEMP%\SaltLauncher\fonts-v2` and
loads them into a private font collection, falling back to Segoe UI / Consolas if a face
fails to load. They are the basalt dashboard's own typefaces, rebuilt as static weight
instances from the google/fonts variable TTFs by `tools\fontgen.py` (SIL OFL 1.1 — see
`fonts\OFL.txt`); GDI+ cannot read the woff2 bundles basalt serves, so static instances
are used. The selftest build embeds no fonts.

`src\Program.cs` contains non-ASCII glyphs (bullet, ellipsis, em-dash, middle dot) in its
UI strings, so it is saved as **UTF-8 with BOM** and build.bat passes `/codepage:65001`.
Keep both: if the BOM is ever stripped *and* the flag removed, the compiler reads the
literals in the system ANSI codepage and garbles them.

Source is a single file, `src\Program.cs`, written for the .NET Framework 4.x compiler
(C# 5 syntax) targeting WinForms.

## Files

- `src\Program.cs` — the whole app (settings, parser, self-test, dashboard + Advanced windows)
- `build.bat` — compiles with `%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe`
- `app.manifest` — asInvoker + DPI-aware
- `fonts\` — Geist / Geist Mono TTF instances embedded by build.bat (SIL OFL 1.1, `fonts\OFL.txt`)
- `tools\fontgen.py` — rebuilds those instances from the google/fonts variable TTFs