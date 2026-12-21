<div align="center">

<img src="docs/icon.png" width="96" alt="HydraClaude">

# HydraClaude

**Run several Claude Desktop profiles side by side on Windows and macOS — and keep them working
across every Claude auto-update.**

[![Download](https://img.shields.io/github/v/release/Meshydra/hydraclaude?label=download&style=flat-square)](https://github.com/Meshydra/hydraclaude/releases/latest)
[![Windows](https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4?style=flat-square)](#requirements)
[![macOS](https://img.shields.io/badge/macOS-14%2B-555555?style=flat-square)](macos/README.md)
[![Ko-fi](https://img.shields.io/badge/Ko--fi-support-FF5E5B?style=flat-square)](https://ko-fi.com/meshydra)

</div>

![manager window](docs/window.png)

Claude Desktop gives you one login. HydraClaude lets you keep your separate accounts apart — work,
personal, a client account — each with its own history, settings and window, switchable from the
notification area.

> HydraClaude is an independent project, not affiliated with or endorsed by Anthropic. "Claude"
> is a trademark of Anthropic. HydraClaude only starts the official Claude Desktop app; it does
> not modify it. Each profile is your own account, used under
> [Anthropic's terms](https://www.anthropic.com/legal/consumer-terms) — it is not a way around
> usage limits or for sharing accounts.

> **On a Mac?** The native macOS build lives in [`macos/`](macos/README.md): a menu bar app with
> the same profiles, launcher and config ideas. Everything below this line is the Windows build.

---

## Why this needs an app at all

Claude Desktop ships as an **MSIX package**, which makes two things awkward:

1. **You cannot just make a shortcut.** The exe under `C:\Program Files\WindowsApps` refuses to
   start directly — always *"Access is denied"*, whatever the file's ACL says. A packaged app
   has to be **activated** through its package identity (AUMID), and activation is also the only
   way to pass `--user-data-dir`, which is what actually separates one profile from another.
2. **It auto-updates.** Every update changes the install path and the package full name, so
   anything that pins a path breaks at the next release.

HydraClaude handles both:

- it activates Claude by AUMID through `IApplicationActivationManager`, never by path;
- it **re-resolves the AUMID from the installed package every time it runs**
  (`FindPackagesByPackageFamily` → `GetPackageApplicationIds`), so a new Claude version changes
  nothing;
- nothing it owns lives inside the package — the exe, its config and all profile data sit in
  `%LOCALAPPDATA%\ClaudeProfiles`, which an app update never touches.

Start HydraClaude from the Start menu, the desktop or File Explorer, not from a terminal inside
Claude (Claude Code, say). A process started from inside Claude shares its package identity, and
Windows then quietly stores any new folder it makes under `%LOCALAPPDATA%` in Claude's package
cache, which uninstalling or resetting Claude deletes. HydraClaude refuses to run that way.

Result: install it once and forget it. No re-pointing shortcuts after an update.

## Install

**Windows (installer):** download `HydraClaude-<version>-x64.msi` from the [latest release][latest]
and run it. It installs for every user into `Program Files\HydraClaude` with a Start menu entry.
The *Link handling* feature is optional and ticked by default. It lets Windows send SSO sign-in
(`claude://`) and web links to HydraClaude, which you then pick in *Settings > Apps > Default apps*.
Untick it and HydraClaude registers nothing at all; *Paste sign-in link* still works. Silent
installs for IT: `msiexec /i HydraClaude-<version>-x64.msi /qn`, or add `ADDLOCAL=Main` to leave
link handling out.

**Windows (no installer):** unzip `HydraClaude-win-x64.zip` into `%LOCALAPPDATA%\ClaudeProfiles`
and run `HydraClaude.exe`. Keep the `.ico` files next to the exe: they're loaded at runtime for the
window and the theme-aware notification-area icon. To uninstall, run `HydraClaude.exe --unregister`
and delete the folder.

**macOS:** open `HydraClaude-macOS.dmg` and drag HydraClaude to Applications (see
[macos/README.md](macos/README.md)).

None of the builds are code-signed yet, so Windows SmartScreen and macOS Gatekeeper warn the first
time you open them.

**Releasing:** push a tag (`git tag v1.1.0 && git push origin v1.1.0`) and
`.github/workflows/release.yml` builds the MSI, the zip and the macOS dmg/zip and publishes them as
a GitHub release. The MSI is `installer/HydraClaude.wxs` (WiX 5); its registry entries mirror
`Links.WriteKeys` in `HydraClaude.cs`, so keep the two in step.

[latest]: https://github.com/Meshydra/hydraclaude/releases/latest

## Requirements

- Windows 10 or 11
- Claude Desktop installed (the MSIX/Store build — the normal one)
- .NET Framework 4.x, which ships with Windows

## Use

The window is one card: header, list, footer, and exactly one primary action.

| Action | What happens |
| --- | --- |
| **Open profile** (or double-click / <kbd>Enter</kbd>) | Launches Claude with `--user-data-dir` set to that profile's folder |
| **New profile** | Name, data folder, and any extra Electron args |
| **Edit** / **Open folder** | Rename or repoint a profile, pick its browser, or open its data folder in Explorer. Renaming keeps the folder, so login and history stay |
| **Close** | Stops every Claude window of the selected profile (asks first; enabled only while it is running) |
| Right-click a row | The above, plus *Create desktop shortcut* and *Remove* |
| **Settings** | Package family / AUMID override, with a *Detect now* readout |

<kbd>Enter</kbd> opens · <kbd>↑</kbd><kbd>↓</kbd> navigate · <kbd>Ctrl</kbd>+<kbd>N</kbd> new ·
<kbd>F2</kbd> edit · <kbd>Del</kbd> remove · <kbd>F5</kbd> refresh · <kbd>Esc</kbd> hides to the
notification area.

Rows marked **Running** already have a window open. That's read from the command lines of the
live `claude.exe` processes, so it's right even for windows HydraClaude didn't start. Each window
is one process tree (its main `claude.exe` and everything under it); *Close* stops that tree.
A lone `claude.exe` with no data folder (the Claude Code CLI has the same name) is never counted.

A **Default** entry is always present and can't be removed (you can rename it): it launches with
no `--user-data-dir`, i.e. your normal installation. Claude 19.x keeps its data in
`%LOCALAPPDATA%\Claude-Data\claude_pzs8sxrjxfjjc` (older builds used `%APPDATA%\Claude`); any open
data folder that no other profile claims counts as this entry, so the next move won't break it.

### Browser per profile

*Edit* has a **Browser** row: Microsoft Edge or Google Chrome (whichever are installed), and which
of that browser's profiles, read live from the browser. Example: a Work profile opens links in
Edge's *Work* profile, so an SSO sign-in lands in the right work account.

This needs Windows to send web links to HydraClaude: the first time you set a browser it offers to
open **Settings > Apps > Default apps > HydraClaude**, where you set HTTP and HTTPS to HydraClaude.
HydraClaude then looks at which Claude window opened the link (its parent process) and opens it
in that profile's browser. Every other link, from any other app or from a profile with no browser
set, goes to the browser that was your default before, so nothing else changes. HTTP and HTTPS are
only offered to Windows while at least one profile has a browser set.

Profile names can't start with a dash or end with a dot, and a data folder can't be the profiles
folder itself, the stock Claude folder, your user or AppData folders, a whole drive, or overlap
another profile's folder. *Remove* checks this again before it sends a folder to the Recycle Bin,
won't do it while that profile is open, and lets Windows warn you if the folder is too big for
the Bin.

### Notification area

Closing the window parks the app by the hidden-icons arrow rather than quitting — a one-time
balloon says so. Right-click the tray icon to launch any profile straight from there;
**Exit HydraClaude** is the real quit. Only one manager runs at a time; launching it again wakes
the parked one.

### SSO sign-in (claude:// links)

Signing in with SSO finishes on a `claude://` link. Claude's own handler starts it with no
profile folder, so the link always lands in the stock window and the profile you are signing
in never gets it.

**Paste sign-in link** (works everywhere): sign in from the profile's window; when the browser asks
to open Claude, choose *Cancel*, copy the *Open Claude* link from the page (it starts with
`claude://`), then in HydraClaude right-click the profile → *Paste sign-in link* (or select it and
press <kbd>Ctrl</kbd>+<kbd>V</kbd>). The link carries a one-time code: it is never saved, and the
clipboard is cleared after it is passed on. The footer reminds you while it is needed.

HydraClaude also registers as a `claude://` handler, and where Windows lets you pick it
(*Settings > Apps > Default apps > HydraClaude*, set *CLAUDE*) every link goes to the open profile on
its own, with a small chooser if several are open. Windows 11 as of December 2026 only offers the
Claude package itself for `claude://`, so on those PCs use Paste.

Windows stores the path of the exe that registered. If you move `HydraClaude.exe`, open its window
once from the new place so the links follow it.

### Command line

```
HydraClaude.exe            # manager window
HydraClaude.exe Work       # launch the "Work" profile directly — what shortcuts call
HydraClaude.exe --gui      # force the window even with other args
HydraClaude.exe --open-url claude://...   # hand a link to the open profile (see below)
HydraClaude.exe --open-web https://...    # open a web link in the calling profile's browser
HydraClaude.exe --unregister              # remove every registry entry HydraClaude made
```

An unknown profile name is created on the spot under `%LOCALAPPDATA%\ClaudeProfiles\<name>`, so
a hand-made shortcut always works. If a profile was renamed, its old shortcut still opens it,
because the folder `ClaudeProfiles\<old name>` still belongs to that profile. The direct-launch path deliberately touches no UI, no WMI and
no theme code.

## Dark mode

Follows the Windows setting, title bar included, and swaps live when you change it.

![dark mode](docs/window-dark.png)

## Icons

![icons](docs/icons.png)

| File | Used for |
| --- | --- |
| `hydra.ico` | exe, window, taskbar, shortcuts — colour, transparent, 16–256px |
| `hydra-tray-light.ico` | notification area on a **light** taskbar — near-black glyph |
| `hydra-tray-dark.ico` | notification area on a **dark** taskbar — white glyph |

All three are generated from `assets/octopus-source.png` by `tools/make_icons.py` (Python +
Pillow). The pink plate is removed by flood-filling the background colour in from the border,
and edge pixels are un-premultiplied against it rather than hard-keyed — that's what stops a
pink fringe appearing on a dark taskbar. The tray glyph is a solid silhouette with the eyes
punched back out: line art disappears at 16px, a silhouette with holes still reads as an
octopus. The right glyph is chosen at runtime from the Windows theme.

## Performance

The app is idle almost all of its life, so the cost of doing nothing is the number that matters.

| | measured |
| --- | --- |
| Full `Win32_Process` command-line scan | **40.6 ms** |
| Plain `claude.exe` process count | **2.7 ms** |
| Idle tick with nothing changed | **2.7 ms** |

Reading a command line forces WMI into every process's PEB, so it can't run on a timer. The
process count is one syscall and only moves when a window opens or closes, so it gates the
expensive query — an idle poll is ~15× cheaper. On top of that:

- the poll timer stops entirely while the window is hidden in the tray;
- the scan runs on a thread-pool thread and only touches the UI when the answer changed;
- the list is owner-drawn and double-buffered, hover repaints only the two rows that changed,
  and every font, brush and pen is created once rather than per paint;
- `System.Management` is never loaded on the direct-launch path.

## Build

No SDK, no NuGet, no build tooling — it compiles with the .NET Framework compiler that ships
with Windows.

```bat
build.cmd
```

That writes `HydraClaude.exe` and the icons to `%LOCALAPPDATA%\ClaudeProfiles`. Regenerate the
icons from the artwork only when it changes:

```bat
python tools\make_icons.py
```

| File | |
| --- | --- |
| `HydraClaude.cs` | config store, package/AUMID resolution, activation, process scan, shortcuts |
| `Theme.cs` | palette, type scale, Windows light/dark detection, dark title bar |
| `Controls.cs` | the owner-drawn profile list and button |
| `HydraClaudeUi.cs` | manager window, tray, dialogs, entry point |
| `SelfTest.cs` | `HydraClaude.exe --selftest`: checks the name, folder, config-merge, window, link, browser and saved-path rules (exit code 0 = pass) |
| `tools/make_icons.py` | artwork → the three icons |

## Config

`%LOCALAPPDATA%\ClaudeProfiles\hydraclaude.json` — plain, indented, hand-editable:

```json
{
  "schema": 1,
  "packageFamilyName": "Claude_pzs8sxrjxfjjc",
  "aumidOverride": "",
  "trayHintShown": true,
  "profiles": [
    { "name": "Default", "dir": "", "extraArgs": "", "lastLaunched": "" },
    { "name": "Work", "dir": "%LOCALAPPDATA%\\ClaudeProfiles\\Work",
      "extraArgs": "", "lastLaunched": "2026-09-22T03:30:46.9224393Z",
      "browser": "edge", "browserProfile": "Profile 4" }
  ],
  "passThroughProgId": "ChromeHTML"
}
```

Writes are atomic (a temp file per process + `File.Replace`). Each save first merges in what other HydraClaude
processes saved (a shortcut adding a profile while the manager sits in the tray), so neither side
wipes the other. A config that fails to parse is copied aside as `hydraclaude.json.bad-<date-time>`
rather than blocking a launch, and one that is only locked for a moment is retried, never reset. On first run the file doesn't exist:
HydraClaude seeds it from whatever profile folders are already in `%LOCALAPPDATA%\ClaudeProfiles`,
plus the stock entry.

`HYDRACLAUDE_THEME=light|dark` forces a palette without touching the Windows setting.

`HYDRACLAUDE_DEMO=1` shows four made-up profiles under `C:\Users\you`, saves nothing and launches
nothing, so screenshots never show real profiles. `tools\screenshots.ps1` uses it to redo the
pictures in `docs\`.

## Enterprise use and privacy

- **Per user, no admin.** Everything lives in `%LOCALAPPDATA%\ClaudeProfiles` and `HKCU`; nothing
  is written to `HKLM` or Program Files, and nothing needs elevation.
- **No network, no telemetry.** HydraClaude never opens a connection; it only starts Claude and
  the browsers you pick.
- **No personal data stored.** The config holds profile labels you type, folder paths (a folder
  under `%LOCALAPPDATA%` is saved as `%LOCALAPPDATA%\...`, so not even the Windows user name),
  extra args, launch times, the chosen browser and its profile *folder* name (`Profile 4`), and the
  ProgId of your previous default browser (`ChromeHTML`). Browser profile display names and
  accounts are read live for the dropdown and never saved. No emails, tokens, cookies or history.
- **Links are checked.** Only `claude:` and `http(s):` links are handled; quotes and spaces are
  escaped and browser profile names must be plain, so a link cannot add command-line arguments.
- **Clean removal.** `HydraClaude.exe --unregister` deletes every registry entry it made (its two
  link handlers, its `Applications\HydraClaude.exe` name, its
  `Software\Clients\StartMenuInternet\HydraClaude` browser entry, its `RegisteredApplications` value and its Start menu shortcut). Then delete
  `%LOCALAPPDATA%\ClaudeProfiles\HydraClaude.exe`, its icons and `hydraclaude.json`; the profile
  folders are yours to keep or delete.
- **All users.** `tools\install-all-users.ps1` (asks for admin once) builds, copies HydraClaude to
  `Program Files\HydraClaude` and registers it machine-wide (`HydraClaude.exe --install-machine`),
  which is what lets Settings > Default apps offer it; run it again to update,
  `--uninstall-machine` (as admin) to remove. Never run it from a terminal inside the Claude app:
  Windows gives that sandbox a private copy of `%LOCALAPPDATA%` and `HKCU`.
- **Unsigned.** The exe is built from this source with the in-box `csc.exe`; sign it with your own
  code-signing certificate if your policy (AppLocker / WDAC / SmartScreen) requires it.

## If Claude ever stops launching

The footer says where the AUMID came from — *"Claude 2.x.y detected"* is the healthy state. If it
ever reads *"Claude not detected"*, the package family changed. Run:

```powershell
Get-StartApps | ? Name -like "*laude*"
```

and paste the AppID into **Settings → AUMID override**. No rebuild needed.

## Notes from building this

Things that aren't obvious, each of which cost a debugging round:

- `GetPackageApplicationIds` returns **complete AUMIDs** (`Claude_pzs8sxrjxfjjc!Claude`), not
  bare application ids — prefixing the family again gives a double-prefixed string that fails to
  activate. The Claude package declares three apps (`Claude`, `SshAskpass`, `SshProxy`), so the
  right one has to be picked by name.
- The Claude **main** process carries no `--user-data-dir` on its command line even when it was
  started with one. Only the child processes (renderer, gpu, utility) show the path Electron
  resolved — including the stock instance, which appears as `%APPDATA%\Claude`.
- A raw `WM_CLOSE` arrives as `CloseReason.None`, **not** `UserClosing`. A close-to-tray app that
  only tests for `UserClosing` quietly exits instead of hiding.
- `Process.MainWindowHandle` is 0 for any form with `ShowInTaskbar = false`, which is every
  dialog here — enumerate the process's windows instead if you script against them.
- WinForms paints `BorderStyle.FixedSingle` with the system frame colour, which glares against a
  dark palette. The text fields here are borderless inside a panel that draws its own rounded
  hairline.

## Design

Built against [awesome-ux-skills](https://github.com/tommyjepsen/awesome-ux-skills) — mainly
`craft`, `dieter-rams-principles`, `cognitive-load-conversion` and `ux-heuristics-review`:
one primary action instead of a rail of equal buttons; warm neutrals on a 4px spacing scale with
four type sizes and no pure `#000`/`#fff`; hairline borders and rounded cards as the single
elevation language, no shadows and no glow; hover, focus-visible, active, disabled and empty
states all designed; a *Remove* that keeps your files unless you tick the box, and then only to
the Recycle Bin. No motion anywhere — correct at 120–250ms, but pure cost on a launcher you open
for two seconds.

---

<div align="center">

Useful? [Buy me a coffee ☕](https://ko-fi.com/meshydra)

</div>
