# Testing Porchlight

Run commands from the repository root. For the core tests (no running core needed):

```powershell
dotnet test tests/Porchlight.Core.Tests/Porchlight.Core.Tests.csproj
```

## Desktop smoke tests

[Build Debug](../build-and-run.md) and set `$app` to the EXE as shown there. Use PowerShell 7.4+ on an interactive Windows desktop. [MachineSpaces.ps1](smoke/MachineSpaces.ps1) starts its own viewer on a private fake gateway.

```powershell
.\tests\smoke\MachineSpaces.ps1 -Exe $app                        # all standard suites
.\tests\smoke\MachineSpaces.ps1 -Exe $app -Suite Spaces,TabClose  # just the affected suites
```

Run the standard set for changes to startup or the shared fixture. For Settings, use `-Suite Settings` or one topic: `SettingsLayout`, `SettingsColors`, `SettingsCursor`, `SettingsTypography`, or `SettingsPersistence`. Standard suites pass `--no-settings` by default to stay isolated from your local `settings.toml`. `SettingsColors` and `SettingsPersistence` pixel luminance assertions require standard (non-High-Contrast) Windows theming; when Windows High Contrast is active, absolute Light/Dark luminance checks are skipped while non-pixel assertions still run. Use `Sidebar` for title bar or sidebar layout, and `TerminalResize` for program-issued resize requests, continued session I/O, size queries, and window-to-grid resizing. Add `-Startup Browse` or `-Startup Select` for those startup modes; keep the fixture in front for `-CheckFocus`.

| For changes to… | Pass to the same script |
| --- | --- |
| Sidebar animation or sidebar-driven resize-repaint pixels | `-Suite SidebarPixels` (or add `-CheckSidebarPixels` to a standard run). Enable Windows animations and keep both successive windows visible on the same monitor. |
| Viewer teardown or recovery after a failed mount | `-Suite ViewerLifetime` or `-Suite ViewerRecovery`. Add `-ViewerLifetimeBatches 6` to the lifetime suite for a longer soak. |
| Settings preview teardown | `-Suite PreviewLifetime` |
| Rendered glyphs or variable font axes | `-Suite FontRendering`. Install variable Cascadia Code and leave the specimen unobscured. |
| Space-switch responsiveness | `-MeasureSwitchTabs 12` instead of `-Suite`. Compare on the same desktop; it measures tab layout, not terminal repaint. |

## Attach to a real core

Use [RealAttach.ps1](smoke/RealAttach.ps1) only to verify real attach, resize, and survival across window close and reopen. Build Debug and put x64 `python.exe` (Python 3) on PATH. From a HerdR terminal on the target interactive desktop:

```powershell
if (!$env:HC_TERMINAL_SOCKET) { throw 'Pass the exact local Windows core pipe to -Pipe.' }
pwsh -NoProfile -File .\tests\smoke\RealAttach.ps1 -Pipe $env:HC_TERMINAL_SOCKET
```

Alternatively, pass the exact local pipe to `-Pipe`. The test creates a uniquely named and labelled `pl-smoke-*` program; it does not accept an existing terminal ID. Leave both successive viewer windows alone. If interrupted, the fixture expires after three minutes. Verify the printed name, label, and original core before removing a leftover finished record.
