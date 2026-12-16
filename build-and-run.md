# Build and launch

Use PowerShell 7.4+ on Windows ARM64 or x64. To launch Porchlight, use an interactive desktop.

- **Build host:** Install the .NET 10 SDK for your OS (ARM64 or x64) and Visual Studio or Build Tools with the Windows 11 SDK 10.0.26100.0, including C++/WinRT. The first restore needs NuGet access.
- **Build target:** Install the MSVC ARM64/ARM64EC tools for ARM64, or the MSVC x64/x86 tools for x64. Also install the **Visual C++ UWP desktop runtime SDK references** (`Microsoft.VCLibs.Desktop`) for each target. In Visual Studio Installer, select the C++ Universal Windows Platform tools and, for ARM64, **C++ Universal Windows Platform support for ARM64/ARM64EC**. A native ARM64 build needs no x64/x86 tools. To cross-compile, add the other target's components if available; a second .NET SDK isn't needed.
- **Run:** Install the .NET 10 runtime and Windows App Runtime 2.7 or later (2.x) matching the **app**, not just the OS. An ARM64 build runs only on ARM64 Windows. An x64 desktop can cross-compile it for another machine, but should install the x64 build locally. Testing an x64 build under emulation on ARM64 needs the x64 runtimes as well.

## Install for daily use

From the repository root, run `.\Install-Porchlight.ps1` in PowerShell, then open **Start → Porchlight**. No administrator access is needed. By default, the script builds Release for your OS architecture. To choose the target explicitly, run `.\Install-Porchlight.ps1 -Platform ARM64` or `.\Install-Porchlight.ps1 -Platform x64` when the selected target’s build tools are installed.

To update or switch architectures, close the installed window and rerun the script. Each install replaces the contents of `%LOCALAPPDATA%\Programs\Porchlight`; keep personal files outside that directory. Your settings are stored separately. Building or cleaning the checkout won’t change the installed copy. To uninstall, delete the `Porchlight` Start menu shortcut and the `%LOCALAPPDATA%\Programs\Porchlight` folder. This leaves your settings intact.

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

The builds coexist in `src\Porchlight.App\bin\ARM64\Debug\net10.0-windows10.0.26100.0\win-arm64\` and `src\Porchlight.App\bin\x64\Debug\net10.0-windows10.0.26100.0\win-x64\`. Use the same platform in the `TargetDir` query to locate a cross-compiled EXE. The build compiles the native helper for that target. Run the unpackaged EXE in its output directory with its DLLs, manifest, and resources beside it. Debug and the installed copy share settings by default; use `& $app --browse --no-settings` to test without attaching to your active terminal or changing your preferences.

## Choose a gateway and terminal

By default Porchlight opens the first live tab in the first space with live terminals on **Local**. Use these launch options for a different starting point:

```powershell
& $app --browse          # Show the catalog without attaching
& $app --machine=yuki    # Start on a configured HerdR machine
& $app --select=yuki/t6  # Open exactly this terminal (use t6 for a local one)
```

A missing exact target leaves the pane empty. The gateway is chosen once at launch: explicit `--pipe`, then `HC_SOCKET`, then the top-level `socket` in `herdr-core/config.toml` (under `XDG_CONFIG_HOME` or, by default, `%APPDATA%`), then the default pipe for your Windows user and `HC_SESSION`. When no core is listening on a discovered gateway, Porchlight automatically locates `herdr-core` (`herdr-core.exe` or `hc.exe`) and starts the local daemon in a clean Windows user environment; an explicit `--pipe` never auto-starts a core. An invalid endpoint or unreadable configuration is an error, not a reason to try another core.

From inside a HerdR terminal, you can explicitly browse **its hosting core**, which may differ from your configured gateway:

```powershell
if (!$env:HC_TERMINAL_SOCKET) { throw 'Supply the exact local core pipe instead.' }
& $app "--pipe=$env:HC_TERMINAL_SOCKET" --browse
```

Switching tabs reuses a live workspace view; it does not reconnect. If a remote route drops, keystrokes may be lost. Check the route in HerdR and select the terminal again once it’s available. If the gateway disconnected, reopen Porchlight. Prefer one interactive viewer per terminal: another viewer can change the program’s grid size.

Reattaching shows the program’s current screen, not a transcript. Ctrl+C copies selected text; with no selection it goes to the program. To copy plain text as soon as you release a mouse selection, turn on **Settings → Terminal → Copy on selection**. The text stays selected, and right-click pastes. With the switch off (the default), right-click copies an active selection instead.

Ctrl+click a web link in a local or remote pane to open it in your default browser. In a local pane, Ctrl+click can also open an existing file or folder from an explicit `file://` link on a Windows drive or a local WSL share. Remote file links are ignored.

To let an editor copy without a selection, enable **Settings → Terminal → Clipboard → Allow terminal programs to write to the clipboard**. This is off by default: when enabled, any program in the focused pane, including a remote program, can replace your Windows clipboard via OSC 52. It cannot read the clipboard this way.

## Agent notifications

Choose at most one switch per launch. Both keep workspace cards and their screen-reader announcements. Neither registers for Windows notification activation.

- `--no-notifications` disables foreground chimes and background Windows notifications.
- `--notification-log=<path>` records chimes and toasts instead of playing or posting them. It appends JSON lines for foreground `chime` events (action and kind only) and background `show`, `withdraw`, and `withdraw_all` actions. The log omits terminal titles and agent messages. Relative paths start in the launch directory.

## Terminal appearance and settings

Use **Settings → Appearance** for colors and **Settings → Terminal** for fonts and cursor. Edits apply to the live pane without clearing it and are saved automatically to `settings.toml` (`%LOCALAPPDATA%\Porchlight\settings.toml` for unpackaged builds, or `LocalState\settings.toml` for packaged MSIX builds). Use `--settings=<path>` for an alternate or portable file, or `--no-settings` for a clean memory-only run.

To start with Windows Terminal’s shared font defaults and a named color scheme for this run only (without modifying `settings.toml`):

```powershell
$wt = Join-Path $env:LOCALAPPDATA 'Packages\Microsoft.WindowsTerminal_8wekyb3d8bbwe\LocalState\settings.json'
& $app "--wt-font=$wt" '--wt-scheme=Catppuccin Mocha'
```

Either option works alone. `--wt-font` reads `profiles.defaults.font`, not per-profile overrides; fonts must be installed locally. `--wt-scheme` looks in the same file (Windows Terminal stable by default); the named scheme must supply all 20 colors as `#RRGGBB`. Neither option modifies Windows Terminal. To override just the family list or font features, use launch switches such as `'--face=Cascadia Code, Segoe UI Emoji'`, `--ss01=1`, or `--calt=0`.
