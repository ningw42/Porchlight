# Build and launch

Use PowerShell 7 on an interactive x64 Windows desktop.

- **Build:** .NET 10 x64 SDK; Visual Studio or Build Tools with MSVC x64 desktop tools, Windows SDK 10.0.26100.0 (including C++/WinRT headers), and the Visual C++ UWP desktop runtime SDK references. The first restore needs NuGet access.
- **Run:** x64 .NET 10 runtime and Windows App Runtime 1.8 x64.

## Install for daily use

From the repository root, run `.\Install-Porchlight.ps1` in PowerShell 7, then open **Start → Porchlight**. No administrator access is needed. The script copies the x64 Release build to `%LOCALAPPDATA%\Programs\Porchlight`; building or cleaning the checkout won’t change the installed copy.

To update, close the installed window and rerun the script. To uninstall, delete the `Porchlight` Start menu shortcut and the `%LOCALAPPDATA%\Programs\Porchlight` folder. This leaves your settings intact.

## Run a development build

From the repository root:

```powershell
dotnet build Porchlight.slnx -c Debug -p:Platform=x64
$app = (Resolve-Path '.\src\Porchlight.App\bin\x64\Debug\net10.0-windows10.0.26100.0\win-x64\Porchlight.exe').Path
& $app
```

The build compiles the native helper. Run the unpackaged EXE in its output directory with its DLLs, manifest, and resources beside it. Debug and the installed copy share settings by default; use `& $app --browse --no-settings` to test without attaching to your active terminal or changing your preferences.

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

If a connection fails, check the selected core or remote route in HerdR, then reopen Porchlight. Prefer one interactive viewer per terminal: another viewer can change the program’s grid size. If a remote route drops, keystrokes may be lost; switch away and back to reattach.

Reattaching shows the program’s current screen, not a transcript. Ctrl+C copies selected text; with no selection it goes to the program.

## Terminal appearance and settings

Use **Settings → Appearance** for colors and **Settings → Terminal** for fonts and cursor. Edits apply to the live pane without clearing it and are saved automatically to `settings.toml` (`%LOCALAPPDATA%\Porchlight\settings.toml` for unpackaged builds, or `LocalState\settings.toml` for packaged MSIX builds). Use `--settings=<path>` for an alternate or portable file, or `--no-settings` for a clean memory-only run.

To start with Windows Terminal’s shared font defaults and a named color scheme for this run only (without modifying `settings.toml`):

```powershell
$wt = Join-Path $env:LOCALAPPDATA 'Packages\Microsoft.WindowsTerminal_8wekyb3d8bbwe\LocalState\settings.json'
& $app "--wt-font=$wt" '--wt-scheme=Catppuccin Mocha'
```

Either option works alone. `--wt-font` reads `profiles.defaults.font`, not per-profile overrides; fonts must be installed locally. `--wt-scheme` looks in the same file (Windows Terminal stable by default); the named scheme must supply all 20 colors as `#RRGGBB`. Neither option modifies Windows Terminal. To override just the family list or font features, use launch switches such as `'--face=Cascadia Code, Segoe UI Emoji'`, `--ss01=1`, or `--calt=0`.
