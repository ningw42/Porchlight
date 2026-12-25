# Test isolation

- Drive contract and window navigation tests without a gateway. Use unrelated opaque IDs, `Next` snapshots and fake time; skip intermediate repaints to exercise coalescing.
- Use private fake gateways for transport and shipping-adapter desktop suites. Drive the gateway-free shell through `MultiplexerFixture` only: keep snapshots and assertions about adapter calls in C#, UI Automation in PowerShell, and pass only named checkpoints and outcomes over the fixture pipe.
- Isolate `MachineSpaces.ps1` launches and `RealColdStart.ps1` from live settings with `--no-settings` or a fixture-owned `--settings=<path>`, pass `--no-notifications` or `--notification-log=<path>` in every automated launcher, and wrap `MachineSpaces.ps1` runs in the `HKCU` notification-registration check.
- Exercise notification settings (including sound previews) through UI Automation with the silent diagnostic channels; reserve real audio and toast activation for manual checks.
- Never mutate live Windows settings or save screenshots to disk. Only the explicitly selected `Shortcuts` suite may use `SendInput`: guard each batch by fixture PID, foreground HWND and idle modifiers. All other automation must target the fixture directly.
- Verify fixture `HWND` pixel ownership before and after `CopyFromScreen` (except `Test-SidebarPixels.ps1`’s bounded topmost A/B sampler), and keep shell-open and clipboard-write paths behind `-c HyperlinkFixture` (except the attended opt-in `SettingsSelection` suite).
- Real-core scripts (`RealAttach.ps1`, `RealColdStart.ps1`) are opt-in: require a disposable core with no unrelated live Porchlight tabs for `RealAttach.ps1`, interact only with fixtures created by the run, and verify terminal or scratch-daemon identity on the original pipe before selection, input, or any destructive cleanup.

# Guides

- For running unit tests, selecting desktop smoke suites, OS gates, manual checks, or real-core scripts, see [Testing Porchlight](TESTING.md).
