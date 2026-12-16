# Testing Porchlight

Run commands from the repository root with the .NET 10 SDK for your Windows host (ARM64 or x64). The core tests need no running core:

```powershell
dotnet test tests/Porchlight.Core.Tests/Porchlight.Core.Tests.csproj
```

## Desktop smoke tests

[Build Debug](../build-and-run.md#run-a-development-build) and set `$app` to the EXE for the target under `bin\ARM64\Debug` or `bin\x64\Debug` as shown there. Use PowerShell 7.4+ on an interactive desktop with the [.NET and Windows App runtimes](../build-and-run.md) for that target. [MachineSpaces.ps1](smoke/MachineSpaces.ps1) starts its own viewer on a private fake gateway.

```powershell
.\tests\smoke\MachineSpaces.ps1 -Exe $app                        # all standard suites
.\tests\smoke\MachineSpaces.ps1 -Exe $app -Suite TabClose,ShellExit,Spaces -CheckFocus  # tab and space handoffs, keyboard focus
```

Every standard fixture checks the restored main window’s size (80% of the launch display’s work area on each axis), centering, and initial sidebar state before changing the layout. Use `-Suite TerminalResize -Verbose` for a quick check with physical bounds and DPI. Moving an open window does not test startup on another display.

Run the standard set for changes to startup or the shared fixture. Run `-Suite SettingsFocus` on a foreground desktop to verify the first keystroke after closing Settings. It is also included in `-Suite Settings -CheckFocus`. For the other Settings checks, use `-Suite Settings` or one topic: `SettingsPlacement`, `SettingsLayout`, `SettingsColors`, `SettingsCursor`, `SettingsTypography`, or `SettingsPersistence`. Standard suites pass `--no-settings` by default to stay isolated from your local `settings.toml`. All fixture launchers disable chimes and toasts with `--no-notifications` or record them silently with `--notification-log` in a private JSONL file. The runner compares the fixture executable’s HKCU notification registration before and after the suites; never test against live speakers or Notification Center. `SettingsColors`, `SettingsPersistence`, `Sidebar`, `SpaceRows`, and `SettingsLayout` pixel checks require standard (non-High-Contrast) Windows theming, and backdrop translucency/Mica contrast checks also require Windows Transparency Effects (plus Windows 11 for Mica vs Mica Alt); when those OS gates are off, pixel assertions skip cleanly while all UIA, physical frame-geometry, and hit-test assertions still run. Qualify the extended title bars on Windows 11 with title-bar customization support; these suites do not qualify the native-caption fallback. `SettingsPlacement` checks initial bounds and reactivation; `Sidebar` and `SettingsLayout` check maximized client alignment with the work area. All three report when mixed-DPI coverage is unavailable. Use `Sidebar` for title bar or sidebar layout, and `TerminalResize` for flush workspace and first-cell bounds, program-issued resize requests, continued session I/O, size queries, and window-to-grid resizing. Add `-Startup Browse` or `-Startup Select` for those startup modes; keep the fixture in front for `-CheckFocus`.

Run `-Suite SpaceRows` to check that adding, pruning, or renaming a space preserves the other rows and the active viewer. Keep the sidebar visible for transient label pixel checks. These run only with Windows animations enabled and High Contrast off; row identity, selection, and viewer checks always run. Add `-CheckFocus` to check keyboard focus on the selected row.

### Retained workspace terminals

- `WarmSwitch` (standard) needs the fixture visible. It samples owned pane pixels through tab and machine changes after 2,000 history lines, checks primary and alternate screens, selection, viewport position, focus and VT replies, and verifies hidden grids only catch up on reveal.
- `ViewerLifetime` checks zero renderers while browsing, one at default startup, two across 62 switches, and one after a background exit, foreground exit or space prune. It reports private working set and checks dedicated GPU release when the adapter reports a measurable increase for the second renderer. `Backstage` checks that switching among descendants adds only one renderer over two visited Roots.

### Agents and notifications

- `Agents` checks switcher alignment, the attention badge, the root-only roster, exact jumps, and shared seen labels. A completion behind Settings must stay unread until the main window regains focus.
- `Backstage` uses the foreground fixture window to exercise all three stacks, ancestor search, keyboard selection, cross-space and cross-machine visits, and `--select`. It checks non-selectable group headers, delayed and unanswered layout reads, sidebar resizing, covered completion and handoff, scope changes, final output, and dismissal without reattaching. For a manual keyboard check, use a shell with word movement and verify that Alt+Left moves in the card rather than navigating.
- `AgentNotices` checks card priority, collapsed-sidebar visibility, dismissal, exact and stale jumps, and withdrawal when a slow attachment becomes ready behind Settings. With `-CheckFocus`, it also checks cold jumps from a focused tab header to another space.
- `BackgroundNotifications` checks silence for the viewed terminal, one `NeedsInput` chime for another terminal while Settings is active, and only toasts while minimized. Restoring behind Settings clears toasts, a delayed tab creation reveals the previous pane’s unread alert, and the original prompt card still opens its terminal—all without another chime.

Add `-CheckFocus` to verify terminal focus and typing. Actual sound playback, Windows toast clicks, and screen-reader announcements are [manual checks](#manual-windows-notification-activation).

### Live hyperlink activation and multiple terminal views

Build the dedicated `HyperlinkFixture` configuration for these opt-in suites. It replaces shell launches with digests and clipboard writes (including OSC 52) with a counter at compile time. Its private driver probes native links and can simulate a close error after releasing the card renderer. Neither suite opens a browser or file handler or changes the system clipboard.

- `-Suite Hyperlinks` drives Mark-mode activation on both `t74` twins. It checks real control events and shell-boundary digests, not physical mouse routing; no desktop click or installed WSL distro is needed.
- `-Suite MultiView` needs the fixture in the foreground. It opens a remote child from the Space stack over a live local workspace. It checks focus on refusal, disconnect and explicit dismissal, clipboard and hyperlink isolation, live settings, animated and instant sidebar resizing, and recovery after delayed teardown. It also probes the hidden Root’s cursor mode and clipboard isolation. Expect three renderers with the card open and two after dismissal.

```powershell
$project = './src/Porchlight.App/Porchlight.App.csproj'
dotnet build $project -c HyperlinkFixture
$out = dotnet msbuild $project -nologo -p:Configuration=HyperlinkFixture -getProperty:TargetDir
.\tests\smoke\MachineSpaces.ps1 -Exe (Join-Path $out 'Porchlight.exe') -Suite Hyperlinks,MultiView
```

### Live selection, copy/paste, and OSC 52 writes

`SettingsLayout` and `SettingsPersistence` are clipboard-free: they check the Clipboard card and switch, independence from Copy on selection, preview non-replay, and how the permission is saved and restored. To test actual clipboard delivery, use a **disposable Windows desktop with clipboard history, sync, and VM/remote clipboard sharing disabled**. The opt-in suite overwrites the clipboard; it does not save, print, or restore its previous contents.

```powershell
.\tests\smoke\MachineSpaces.ps1 -Exe $app -Suite SettingsSelection
```

Run from an interactive PowerShell console with the runner and fixture visible side by side. Type `YES` at the consent prompt. Drag-select, right-click, or press the indicated shortcuts only in the fixture pane, then return to the console and press Enter. If asked to activate the fixture, click its title bar and leave it active without pressing Enter. Otherwise let the suite move focus; it does not inject desktop input.

The private fake gateway sends OSC 52 writes while permission goes off → on → off on the same native pane, checks that the enabled but unfocused pane cannot write, and repeats enabled writes on a new pane. After restart it checks both persisted states. Each query (`?`) is followed by a terminal status request: only the known status reply is accepted. The mouse and keyboard checks verify ordinary selection, right-click, Ctrl+C, Ctrl+Shift+C, and Ctrl+V with OSC 52 both off and on.

### Manual Windows notification activation

On a desktop where Windows notifications are enabled, launch Porchlight normally with a non-sensitive test agent. Maximize the window, minimize it, and let an unwatched agent request input. Click the Windows notification: the window should return maximized with keyboard focus on that terminal. Repeat with the maximized window behind another app. Dismiss a third toast in Windows instead of clicking it; the card for that other terminal should remain in the workspace. With the main window visible but unfocused, click the card directly: the click should open the terminal you saw on the card. With a screen reader, check that only new foreground cards are announced by Porchlight; returning should not repeat a background alert. These OS interactions are deliberately not automated.

To check the sounds, enable notification audio and turn off Do Not Disturb for the test:

1. In `mmsys.cpl` → **Sounds**, note the original assignments for **Calendar Reminder** (`Notification.Reminder`) and **Notification** (`Notification.Default`). Choose distinct sounds if necessary and apply.
2. While viewing a different terminal in Porchlight, have the agent request input, then complete a turn in a separate update. Listen for Calendar Reminder, then Notification. Check that the chimes follow **System Sounds** in Volume Mixer and trigger a visual alert if Sound Sentry is enabled.
3. Repeat with Porchlight minimized. Only Windows toasts should play sounds, matching the foreground chimes in step 2: **Calendar Reminder** for input requests and **Notification** for completed turns. Returning to Porchlight should be silent.
4. Set one event to **(None)** and apply. Repeat both checks: that event should be silent on both routes, with no fallback beep, and the other should still play. Restore the original Windows settings.

### Manual sidebar scrollbar check

1. Expand enough machines or shorten the window until the sidebar scrolls. Hover over the scrollbar: the expanded track should stay clear of the machine chevrons, create buttons, and space rows.
2. Click a chevron and the right edge of a visible space row. Each should activate its control without grabbing the scrollbar. Drag the thumb to the bottom and select the last space.
3. Repeat with Windows **Settings → Accessibility → Visual effects → Always show scrollbars** both off and on, then restore the original setting.

### Manual Settings pointer check

Type in a pane, click **Settings**, close it, and type again without clicking: the first key must reach that pane. Repeat from a different pane. Then focus the sidebar toggle, click **Settings**, and close it: Space must toggle the sidebar rather than type into the terminal. The desktop suite uses UI Automation Invoke; posting mouse messages to the fixture input HWND does not exercise a WinUI pointer click. Do not inject clicks into the shared desktop.

### Manual OS theme & High Contrast backdrop checks

Automated smoke suites never mutate live Windows desktop settings. To verify live OS transitions manually:

1. Open **Settings → Appearance**; choose **System** and **None**. With both windows open, switch Windows **Settings → Personalization → Colors → Choose your default app mode** from Light to Dark and back. Both windows should repaint in place (solid backdrop: `#F3F3F3` Light / `#202020` Dark). In Settings, check the extended title-bar surface, all three caption glyphs, navigation pane, and page. Close and reopen Settings: it should use the current polarity immediately, without a flash of the launch theme.
2. With Windows in Light app mode, force Porchlight to **Dark**, activate MainWindow, then return to Settings and select **System**. Repeat with Windows in Dark app mode, returning from forced **Light**. Try **Mica**, **Mica Alt**, **Acrylic**, and **None**: the title bar should continue the backdrop, with legible buttons on the first switch. Double-click empty title-bar space to maximize/restore, drag it to move, right-click for the system menu, and hover Maximize for Snap Layouts when enabled; on a mixed-DPI desktop, verify those live pointer gestures and main-window tab clicks on both displays.
3. Enable a Windows High Contrast theme (**Settings → Accessibility → Contrast themes**). On each backdrop, both windows should use the active High Contrast `COLOR_WINDOW` background and Settings caption glyphs should remain legible. Turn contrast off and confirm both windows recover. Under High Contrast, `-Suite SettingsColors,Sidebar,SettingsLayout` should skip absolute pixel probes but still pass geometry, hit-test, and UIA checks. Restore your original Windows settings when finished.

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

Outside a HerdR terminal, pass the exact local pipe to `-Pipe`. Prefer a disposable core: Porchlight can save the fixture’s space in the core’s `porchlight` document. The test creates a uniquely named `pl-smoke-*` program with a private `porchlight.space` label and verifies it is the only tab in its space; it does not accept an existing terminal ID. Leave both successive viewer windows alone. If interrupted, the fixture expires after three minutes. Verify the printed name, label, and original core before removing a leftover finished record.

Both real-core scripts default to the build for your OS architecture. Add `-Platform ARM64` or `-Platform x64` to select another output, and `-Configuration Release` to test Release instead of Debug.

Use [RealColdStart.ps1](smoke/RealColdStart.ps1) to verify cold launch against an installed local `herdr-core` in an isolated scratch session (`HC_SESSION`, `XDG_STATE_HOME`, and `XDG_CONFIG_HOME`). It confirms Porchlight transitions through `"Starting HerdR…"` to a connected Local machine, verifies the auto-started scratch daemon stays alive after Porchlight closes, and stops only that scratch core in `finally`:

```powershell
pwsh -NoProfile -File .\tests\smoke\RealColdStart.ps1 -Configuration Debug
```
