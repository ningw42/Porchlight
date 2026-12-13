# Testing Porchlight

Run commands from the repository root with the .NET 10 SDK for your Windows host (ARM64 or x64). The core tests need no running core:

```powershell
dotnet test tests/Porchlight.Core.Tests/Porchlight.Core.Tests.csproj
```

## Desktop smoke tests

[Build Debug](../build-and-run.md#run-a-development-build) and set `$app` to the EXE for the target under `bin\ARM64\Debug` or `bin\x64\Debug` as shown there. Use PowerShell 7.4+ on an interactive desktop with the [.NET and Windows App runtimes](../build-and-run.md) for that target. [MachineSpaces.ps1](smoke/MachineSpaces.ps1) starts its own viewer on a private fake gateway.

```powershell
.\tests\smoke\MachineSpaces.ps1 -Exe $app                        # all standard suites
.\tests\smoke\MachineSpaces.ps1 -Exe $app -Suite Spaces,TabClose  # just the affected suites
```

Run the standard set for changes to startup or the shared fixture. Run `-Suite SettingsFocus` on a foreground desktop to verify the first keystroke after closing Settings. It is also included in `-Suite Settings -CheckFocus`. For the other Settings checks, use `-Suite Settings` or one topic: `SettingsLayout`, `SettingsColors`, `SettingsCursor`, `SettingsTypography`, or `SettingsPersistence`. Standard suites pass `--no-settings` by default to stay isolated from your local `settings.toml`. `SettingsColors` and `SettingsPersistence` pixel luminance assertions require standard (non-High-Contrast) Windows theming, and backdrop translucency/Mica contrast checks also require Windows Transparency Effects (plus Windows 11 for Mica vs Mica Alt); when those OS gates are off, pixel assertions skip cleanly while all UIA assertions still run. Qualify the extended title bars on Windows 11 with title-bar customization support; these suites do not qualify the native-caption fallback. Use `Agents` for Spaces/Agents switcher alignment (row edges, label centers, and attention badge), the agent roster, exact jumps, and shared seen labels; add `-CheckFocus` to verify typing across mode switches and seen updates on window reactivation. Use `Sidebar` for title bar or sidebar layout, and `TerminalResize` for flush workspace and first-cell bounds, program-issued resize requests, continued session I/O, size queries, and window-to-grid resizing. Add `-Startup Browse` or `-Startup Select` for those startup modes; keep the fixture in front for `-CheckFocus`.

### Live mouse selection and clipboard

Run `-Suite SettingsSelection` in an interactive PowerShell console on a disposable desktop with clipboard sharing disabled. This opt-in suite **replaces the clipboard**. It uses a private fake gateway and waits for you to drag-select and right-click fixture words; it never injects mouse input. Keep the runner and fixture visible side by side. The suite checks clipboard text, selection retention, and paste delivery before and after toggling on the same pane, on a newly mounted pane, and after relaunch. It also checks keyboard copy and paste with the setting off. Unattended Settings layout and persistence suites do not need clipboard access.

### Manual sidebar scrollbar check

1. Expand enough machines or shorten the window until the sidebar scrolls. Hover over the scrollbar: the expanded track should stay clear of the machine chevrons, create buttons, and space rows.
2. Click a chevron and the right edge of a visible space row. Each should activate its control without grabbing the scrollbar. Drag the thumb to the bottom and select the last space.
3. Repeat with Windows **Settings → Accessibility → Visual effects → Always show scrollbars** both off and on, then restore the original setting.

### Manual Settings pointer check

Type in a pane, click **Settings**, close it, and type again without clicking: the first key must reach that pane. Repeat from a different pane. Then focus the sidebar toggle, click **Settings**, and close it: Space must toggle the sidebar rather than type into the terminal. The desktop suite uses UI Automation Invoke; posting mouse messages to the fixture input HWND does not exercise a WinUI pointer click. Do not inject clicks into the shared desktop.

### Manual OS theme & High Contrast backdrop checks

Automated smoke suites never mutate live Windows desktop settings. To verify live OS transitions manually:

1. Open **Settings → Appearance**; choose **System** and **None**. With both windows open, switch Windows **Settings → Personalization → Colors → Choose your default app mode** from Light to Dark and back. Both windows should repaint in place (solid backdrop: `#F3F3F3` Light / `#202020` Dark). In Settings, check the extended title-bar surface, all three caption glyphs, navigation pane, and page. Close and reopen Settings: it should use the current polarity immediately, without a flash of the launch theme.
2. With Windows in Light app mode, force Porchlight to **Dark**, activate MainWindow, then return to Settings and select **System**. Repeat with Windows in Dark app mode, returning from forced **Light**. Try **Mica**, **Mica Alt**, **Acrylic**, and **None**: the title bar should continue the backdrop, with legible buttons on the first switch. Double-click empty title-bar space to maximize/restore, drag it to move, right-click for the system menu, and hover Maximize for Snap Layouts when enabled.
3. Enable a Windows High Contrast theme (**Settings → Accessibility → Contrast themes**). On each backdrop, both windows should use the active High Contrast `COLOR_WINDOW` background and Settings caption glyphs should remain legible. Turn contrast off and confirm both windows recover. Under High Contrast, `-Suite SettingsColors` should skip absolute pixel probes but still pass non-pixel checks. Restore your original Windows settings when finished.

| For changes to… | Pass to the same script |
| --- | --- |
| Sidebar animation or sidebar-driven resize-repaint pixels | `-Suite SidebarPixels` (or add `-CheckSidebarPixels` to a standard run). Enable Windows animations and keep both successive windows visible on the same monitor. |
| Viewer teardown or recovery after a failed mount | `-Suite ViewerLifetime` or `-Suite ViewerRecovery`. Add `-ViewerLifetimeBatches 6` to the lifetime suite for a longer soak. |
| Settings preview teardown | `-Suite PreviewLifetime` |
| Rendered glyphs or variable font axes | `-Suite FontRendering`. Install variable Cascadia Code and leave the specimen unobscured. |
| Space-switch responsiveness | `-MeasureSwitchTabs 12` instead of `-Suite`. Compare on the same desktop; it measures tab layout, not terminal repaint. |

## Attach and cold start with a real core

Use [RealAttach.ps1](smoke/RealAttach.ps1) only to verify real attach, resize, and survival across window close and reopen. Build Debug and put Python 3 (`python.exe`) on PATH; native ARM64 Python works, and its architecture need not match Porchlight. From a HerdR terminal on the target interactive desktop:

```powershell
if (!$env:HC_TERMINAL_SOCKET) { throw 'Pass the exact local Windows core pipe to -Pipe.' }
pwsh -NoProfile -File .\tests\smoke\RealAttach.ps1 -Pipe $env:HC_TERMINAL_SOCKET
```

Outside a HerdR terminal, pass the exact local pipe to `-Pipe`. The test creates a uniquely named and labelled `pl-smoke-*` program; it does not accept an existing terminal ID. Leave both successive viewer windows alone. If interrupted, the fixture expires after three minutes. Verify the printed name, label, and original core before removing a leftover finished record.

Both real-core scripts default to the build for your OS architecture. Add `-Platform ARM64` or `-Platform x64` to select another output, and `-Configuration Release` to test Release instead of Debug.

Use [RealColdStart.ps1](smoke/RealColdStart.ps1) to verify cold launch against an installed local `herdr-core` in an isolated scratch session (`HC_SESSION`, `XDG_STATE_HOME`, and `XDG_CONFIG_HOME`). It confirms Porchlight transitions through `"Starting HerdR…"` to a connected Local machine, verifies the auto-started scratch daemon stays alive after Porchlight closes, and stops only that scratch core in `finally`:

```powershell
pwsh -NoProfile -File .\tests\smoke\RealColdStart.ps1 -Configuration Debug
```
