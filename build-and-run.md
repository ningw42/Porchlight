# Build and launch

Use PowerShell 7.4+ on Windows ARM64 or x64. To launch Porchlight, use an interactive desktop.

- **Build host:** Install the .NET 10 SDK for your OS (ARM64 or x64) and Visual Studio or Build Tools with the Windows 11 SDK 10.0.26100.0, including C++/WinRT. The first restore needs NuGet access.
- **Build target:** Install the MSVC ARM64/ARM64EC tools for ARM64, or the MSVC x64/x86 tools for x64. A native ARM64 build needs no x64/x86 tools. To cross-compile, add the other target's components if available; a second .NET SDK isn't needed.
- **Run:** Install the .NET 10 runtime and Windows App Runtime 2.7 or later (2.x) matching the **app**, not just the OS. An ARM64 build runs only on ARM64 Windows. An x64 desktop can cross-compile it for another machine, but should install the x64 build locally. Testing an x64 build under emulation on ARM64 needs the x64 runtimes as well.

## Install for daily use

From the repository root, run `.\Install-Porchlight.ps1` in PowerShell, then open **Start → Porchlight**. No administrator access is needed. By default, the script builds Release for your OS architecture. To choose the target explicitly, run `.\Install-Porchlight.ps1 -Platform ARM64` or `.\Install-Porchlight.ps1 -Platform x64` when the selected target’s build tools are installed.

To update or switch architectures, close the installed window and rerun the script, or pass `-Restart` to close Porchlight if running and launch it after installation. Each install replaces the contents of `%LOCALAPPDATA%\Programs\Porchlight`; keep personal files outside that directory. Your settings are stored separately. Building or cleaning the checkout won’t change the installed copy. To uninstall, delete the `Porchlight` Start menu shortcut and the `%LOCALAPPDATA%\Programs\Porchlight` folder. This leaves your settings intact.

## Run a development build

From the repository root:

```powershell
$project = '.\src\Porchlight.App\Porchlight.App.csproj'
dotnet build $project -c Debug                       # defaults to your OS architecture
$out = dotnet msbuild $project -nologo -p:Configuration=Debug -getProperty:TargetDir
$app = Join-Path $out 'Porchlight.exe'
& $app
```

For solution builds, specify the platform rather than relying on the solution configuration order. The same overrides work for direct project builds:

```powershell
dotnet build Porchlight.slnx -c Debug -p:Platform=ARM64
dotnet build Porchlight.slnx -c Debug -p:Platform=x64
```

The builds coexist in `src\Porchlight.App\bin\ARM64\Debug\net10.0-windows10.0.26100.0\win-arm64\` and `src\Porchlight.App\bin\x64\Debug\net10.0-windows10.0.26100.0\win-x64\`. Use the same platform in the `TargetDir` query to locate a cross-compiled EXE. The build compiles the native helper for that target. Run the unpackaged EXE in its output directory with its DLLs, manifest, and resources beside it. Debug and the installed copy share settings by default; use `& $app --browse --no-settings` to test without attaching to your active terminal or changing your preferences. See [Testing Porchlight](tests/TESTING.md) to run the unit and desktop smoke suites.

## Terminal Playground

Build the standalone replacement [terminal view and surface](docs/adr/0001-terminal-surface.md) without the daily app, a multiplexer, or a running shell. Resize the window to see the measured cell and grid sizes alongside the rendered specimen. **Hide terminal** releases its swap chain and asks for another cursor reply; **Reset and replay** works while hidden too.

Click the initial specimen to type. Watch the keyboard, paste and reply byte counts; the specimen does not echo input. Ctrl+V and Ctrl+Shift+V request clipboard text from the Playground. A line break outside bracketed paste mode or an embedded end marker prompts for **Paste anyway** or **Dismiss**. Approval sends the original text once to the same terminal, even if the clipboard has changed. **Paste sample** and **Unsafe sample** exercise the normal and confirmation paths without reading the clipboard.

Select text and press **Ctrl+C** to copy and clear, or **Ctrl+Shift+C** to keep the highlight. With no copyable text, **Ctrl+C** reaches the program. Right-click copies and clears a selection or pastes when there’s nothing to copy. Turn on **Copy on selection** to copy on left release, keep the highlight and use right-click for paste. Hold **Shift** to use local gestures when a program owns the mouse. Read-only samples and completed shells support copying, not paste.

Program clipboard writes are off by default. **Allow OSC 52 writes** lets a focused program, including a remote editor, replace or clear the Windows clipboard. It never grants reads. To try it, open **OSC 52**, focus the terminal and type **w** to copy `Porchlight OSC 52` or **c** to clear the clipboard.

Open **OSC 8** and hold **Ctrl** over **Example site** to see the hand and underline. Click to open it in your browser without moving terminal focus. Use **Ctrl+Shift+click** when a program owns the mouse. The Playground accepts only explicit HTTP(S) links: **Local file** is blocked and plain text is not clickable.

**Local shell** starts PowerShell 7, Windows PowerShell or Command Prompt, in that order of availability. Type `exit` to leave the final screen scrollable. **Close shell**, changing specimens or closing the window stops the local process tree. The Playground uses Microsoft’s packaged ConPTY because the inbox console host can drop Kitty graphics. Only the child environment advertises `TERM=xterm-256color` and `TERM_PROGRAM=ghostty`.

**TUI probe** checks raw VT. Type **i** at **READY** to check size replies and an inline PNG. **Key probe** checks Win32 and Kitty key events and focus reports. See [Playground qualification](tests/TESTING.md#terminal-foundation) and the [offline Pi check](tests/TESTING.md#attended-pi-check).

**Mouse** shows the last pointer report over numbered history. Try **Hover** or **Alt scroll**, and compare **Ctrl+wheel bubbled** with and without tracking. **Mouse probe** shows SGR reports received by the ConPTY child; type **q** to exit. See [attended mouse checks](tests/TESTING.md#attended-mouse-reporting-checks).

**Selection** opens read-only numbered history. Double-click either half of `softwrap` across the first two rows, then choose **Inspect**. **Clear selection** also works on exited shells, but selection text inspection is for specimens only. See [attended edge checks](tests/TESTING.md#attended-selection-checks) for **Full screen**.

**Kitty PNG** shows a red image between two text markers. Try **Clear** then **Redraw ID**, or **Blue PNG** to replace it. **Delete** also frees the image data. **Switch view** toggles between two terminal views whose surfaces use the same image ID independently.

Choose **Appearance** to try the font, palette, cursor and scrollbar controls on numbered history. **Snapshot** and **Cold attach** mount a fresh view. Press **Next chunk** three times to inspect READY, partial history and FINISH with live output. For cold attachment, press **Release sync** to reveal the alternate screen, then **Exit alternate** and **Top** to inspect line 0001.

```powershell
$playground = '.\src\Porchlight.Terminal.Playground\Porchlight.Terminal.Playground.csproj'
dotnet build $playground
$dir = dotnet msbuild $playground -nologo -getProperty:TargetDir
$exe = Join-Path $dir 'Porchlight.Terminal.Playground.exe'
& $exe
```

The first build per target downloads [libghostty-vt 1.1.0](https://release.files.ghostty.org/libghostty-vt/1.1.0/SHA256SUMS), verifies SHA-256 and caches it under `src/Porchlight.Terminal/obj/<Platform>`. To supply the archive offline, add `-p:GhosttyArchive=C:\cache\ghostty-vt-1.1.0-x86_64-windows-gnu.zip` (use `aarch64` instead of `x86_64` for ARM64). The digest check still applies; NuGet packages must also be available. Use the same platform override on build and the directory query when cross-compiling. See [terminal checks](tests/TESTING.md#terminal-foundation) for tests and automated replay.

## Choose a local core and terminal

By default Porchlight opens the first live tab in the first space with live terminals on your local machine, shown under its Windows hostname. Use these launch options for a different starting point:

```powershell
& $app --browse          # Show the catalog without attaching
& $app --machine=yuki    # Start on a machine configured in herdr-core
& $app --select=yuki/t6  # Open this exact tab or Backstage card (use t6 locally)
```

A missing exact target leaves the pane empty (for a Backstage target, `--select` enters its origin space or machine underneath unless `--browse` is set). To add a standalone tab from the command line, run `hc run --no-parent --label porchlight.space=<id>` (without `--no-parent`, a child stays in Backstage).

Porchlight connects to a local `herdr-core` daemon running under your Windows account. It chooses the pipe once at launch, in this order:

1. An explicit `--pipe=<path>`
2. `HC_SOCKET`
3. The top-level `socket` in `herdr-core/config.toml` (under `XDG_CONFIG_HOME` or, by default, `%APPDATA%`)
4. The default pipe for your Windows user and `HC_SESSION`

If no core is listening on an automatically discovered pipe, Porchlight locates `herdr-core.exe` or `hc.exe` and starts the local core using Porchlight’s environment. An explicit `--pipe` never starts a core. An invalid endpoint or unreadable configuration is an error, not a reason to try another core.

From inside a `herdr-core` terminal, you can explicitly browse **its hosting core**, which may differ from your configured local core:

```powershell
if (!$env:HC_TERMINAL_SOCKET) { throw 'Supply the exact local core pipe instead.' }
& $app "--pipe=$env:HC_TERMINAL_SOCKET" --browse
```

Returning to a visited tab reuses its live terminal view without reconnecting. If a remote route drops, keystrokes may be lost. Check the route with `hc machine ls` from the shell that launched Porchlight. If you used `--pipe`, run the command in a separate PowerShell window after setting `$env:HC_SOCKET` to that exact pipe path. Stay on the machine to resume the selected space and terminal automatically when the route recovers. If you switch machines, Porchlight leaves your new selection alone. If Porchlight loses its connection to the local core, reopen Porchlight. Prefer one interactive client per terminal session: another client can change the program’s grid size.

Cold-attaching requests the program’s current screen and up to 2,000 history lines rather than a full transcript; warm tab switches keep the local viewport intact.

## Window shortcuts

These shortcuts work in the current main window, even with a terminal focused. Each press acts once. Release and press again to move another step.

| Action | Default shortcut | Settings ID |
| --- | --- | --- |
| New tab | `Ctrl+Shift+T` | `create_tab` |
| Close current tab | `Ctrl+Shift+W` | `close_current_tab` |
| Previous tab | `Ctrl+Shift+Left` | `previous_tab` |
| Next tab | `Ctrl+Shift+Right` | `next_tab` |
| New space on the current machine | `Ctrl+Shift+N` | `create_space` |
| Previous space | `Ctrl+Shift+Up` | `previous_space` |
| Next space | `Ctrl+Shift+Down` | `next_space` |
| Previous agent | `Ctrl+Shift+Alt+Up` | `previous_agent` |
| Next agent | `Ctrl+Shift+Alt+Down` | `next_agent` |
| Open Settings | `Ctrl+,` | `open_settings` |
| Show or hide the sidebar | `Ctrl+Shift+B` | `toggle_sidebar` |
| Switch between Spaces and Agents | `Ctrl+Shift+S` | `switch_sidebar_mode` |

Space navigation crosses machines. A new space goes on the selected machine, even if the focused session runs elsewhere. Switching sidebar mode leaves a collapsed sidebar closed.

Open **Settings → Shortcuts** to search actions by name, group or description. Select a row, press a combination, then choose **Set shortcut** or press Enter. Changes apply to the main window immediately, even with Settings open, and save automatically. Use **Unassign** to release a shortcut, **Restore default** to put it back, or **Reset all shortcuts** in the toolbar to restore the entire catalog, including actions hidden by search or the Modified filter.

**Modified** counts every action that differs from its default, including defaults used by another action. Follow the owner link to free an occupied shortcut first. Binding copy or paste can prevent the terminal from receiving it, and Windows may intercept some combinations.

For **manual file edits**, close Porchlight, edit just the entries you want in [settings.toml](#terminal-appearance-and-settings), then restart. Write `Ctrl+,` as `Ctrl+OemComma` in TOML.

```toml
[shortcuts]
switch_sidebar_mode = "Ctrl+Shift+E"
close_current_tab = "none"
```

Remove an entry or use `""` to inherit the default. An explicit binding takes precedence over another action’s default, so assigning `Ctrl+Shift+T` to `switch_sidebar_mode` replaces New tab on that chord. Don’t assign the same chord to two entries. `"none"` disables an action and lets the terminal receive its shortcut unless another action claims it.

Chords use one key plus `Ctrl`, `Alt`, `Shift` or `Win`. Only `F1`–`F24` can be bound without `Ctrl`, `Alt` or `Win`.

## Clipboard and hyperlinks

`Ctrl+C` copies selected text and clears the selection (or sends `Ctrl+C` to the program with no selection); `Ctrl+Shift+C` copies selected text without clearing the selection, and `Ctrl+V` / `Ctrl+Shift+V` paste. To copy plain text as soon as you release a mouse selection, turn on **Settings → Terminal → Copy on selection**. The text stays selected, and right-click pastes. With the switch off (the default), right-click copies an active selection instead.

`Ctrl+click` a web link in a local or remote pane to open it in your default browser. In a local pane, `Ctrl+click` can also open an existing file or folder from an explicit `file://` link on a Windows drive or a local WSL share. Remote file links are ignored.

To let an editor copy without a selection, enable **Settings → Terminal → Clipboard → Allow terminal programs to write to the clipboard**. This is off by default: when enabled, any program in the focused pane, including a remote program, can replace your Windows clipboard via OSC 52. It cannot read the clipboard this way.

## Agent notifications

In **Settings → Notifications**, turn off **Agent notifications** to pause all alerts, or turn off just **Needs input** or **Completed turns**. This immediately removes the corresponding workspace cards and Windows notifications. Turning alerts back on keeps your choices and applies only to new activity. The **Agents** list, attention count and read status work the same either way.

Select **Default**, **Reminder**, **Mail**, **IM** or **SMS** to hear the Windows sound, or press ▶ to preview it again. **None** keeps cards, screen-reader announcements and Windows notifications without playing a sound. A batch of foreground alerts plays at most one sound, preferring audible input requests. Windows handles background audio and Do Not Disturb. These choices don't change terminal bells or other apps’ sounds.

Porchlight saves edits in `settings.toml` and loads them before delivering any alerts. Omitted values use these defaults:

```toml
[notifications]
enabled = true

[notifications.needs_input]
enabled = true
sound = "Reminder"

[notifications.done]
enabled = true
sound = "Default"
```

Choose at most one diagnostic switch per launch. Both keep enabled workspace cards and announcements without playing sounds or registering for Windows notification activation:

- `--no-notifications` suppresses chimes, previews and Windows notifications. The settings controls remain usable.
- `--notification-log=<path>` appends JSON lines instead of playing or posting alerts. Each `chime` (including a preview) records only `action` and `sound`. Background `show` entries include `kind` and `sound` (including `None`); `withdraw` and `withdraw_all` record removals. The log omits terminal titles and agent messages. Relative paths start in the launch directory.

## Terminal appearance and settings

Use **Settings → Appearance** for color mode, window backdrop, and schemes, and **Settings → Terminal** for fonts, cursor, scrollbar, and clipboard behavior. Edits update mounted terminal views in place without clearing them (and redraw the read-only Settings preview on visual changes) and are saved automatically to `settings.toml` (`%LOCALAPPDATA%\Porchlight\settings.toml` for unpackaged builds, or `LocalState\settings.toml` for packaged MSIX builds). Use `--settings=<path>` for an alternate or portable file, or `--no-settings` for a clean memory-only run.

To start with Windows Terminal’s shared font defaults and a named color scheme for this run only (without modifying `settings.toml`):

```powershell
$wt = Join-Path $env:LOCALAPPDATA 'Packages\Microsoft.WindowsTerminal_8wekyb3d8bbwe\LocalState\settings.json'
& $app "--wt-font=$wt" '--wt-scheme=Catppuccin Mocha'
```

Either option works alone. `--wt-font` reads `profiles.defaults.font`, not per-profile overrides; fonts must be installed locally. `--wt-scheme` looks in the same file (Windows Terminal stable by default); the named scheme must supply all 20 colors as `#RRGGBB`. Neither option modifies Windows Terminal. To override the family list, coding font features, or sidebar animation for this run, use `'--face=Cascadia Code, Segoe UI Emoji'`, `--ss01=0|1`, `--calt=0|1`, or `--no-sidebar-animation`.
