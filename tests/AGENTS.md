# Invariants

## Smoke tests

- Test the user action, not just the intermediate event that the action is expected to produce. Assert the user-visible outcome.

## Isolation

- Keep default suites independent of live services and user settings. Never change Windows preferences or save screenshots. Reserve real sound and toast activation for [manual checks](TESTING.md#manual-checks).
- Restrict input, capture and cleanup to verified fixtures. Stop on identity uncertainty. Live services, desktop input and clipboard access require explicit opt-in.
- Verify fixture PID, foreground HWND and idle modifiers before every `SendInput` batch.
- On real cores, recheck terminal or daemon identity on the original pipe before selection, input or destructive cleanup.

# Current decisions

## Harnesses

- Exercise coalesced revisions with unrelated opaque IDs, fake time and skipped repaints.
- Use private fake pipes for the shipping adapter. In `MultiplexerFixture`, keep snapshots and adapter assertions in C#, UI Automation in PowerShell, and only named checkpoints and outcomes on the pipe.
- For [terminal qualification](TESTING.md#terminal-foundation), keep the shared VT specimen byte-exact. Test pixels offscreen without XAML; use the Playground for live composition. Start continuous HWND capture before cold attachment and check every delivered frame including the thumb. UI Automation alone misses transient mismatches.
- Compare Unicode ink with same-frame controls, not fixed glyph artwork. Use green on black for VS15 and VS16 so ClearType cannot mimic a red emoji.
- Check Kitty image pixels and both text markers in the same frame. Blank reserved rows can pass text-only checks. Reuse the same image ID across views and distinguish clearing placements from freeing data.
- Check the selection specimen and committed scroll offsets through UI Automation. Keep [physical pointer and fullscreen edge checks](TESTING.md#attended-selection-checks) attended; do not inject pointer input.
- For [mouse reporting](TESTING.md#attended-mouse-reporting-checks), drive controller samples headlessly through packaged ConPTY. Automate only Playground affordances; actual Ctrl+wheel bubbling and device feel require attended checks. Never inject desktop pointer input, even with opt-in.
- For [clipboard and link qualification](TESTING.md#attended-clipboard-and-hyperlink-checks), toggle permissions only over inert output and restore both to off before writable samples. Use fixed paste samples and child receipts. Keep program write/clear keys, link activation and physical gestures out of Playground automation. Never echo unexpected UI text on failure.
- Exercise ConPTY backpressure and shutdown through the scripted console; prove actual process cleanup with the inbox probe. Post plain keys only to the verified foreground Playground input site. Confirm Win32 records, Kitty events and focus bytes in the ConPTY child, not just in host counters. Leave modifiers and layout to headless tests, and use fixed paste text without clipboard access.
- Disable or record notifications in every automated app launch, including previews. Check HKCU registration around [desktop smoke tests](TESTING.md#desktop-smoke-tests) with `MachineSpaces.ps1`.

## Desktop and real-core safeguards

- Only `Shortcuts` may use `SendInput`. Verify HWND ownership before and after `CopyFromScreen`, except for the bounded topmost sidebar sampler.
- Use `HyperlinkFixture` for shipping-app shell-open and clipboard-write tests. Only the [attended SettingsSelection suite](TESTING.md#special-opt-in-desktop-suites) and separately attended Playground checks may overwrite the clipboard, on a disposable desktop.
- For [real-core checks](TESTING.md#real-core-checks), `RealAttach` uses live settings and requires a disposable core without unrelated Porchlight tabs. `RealColdStart` uses a scratch daemon.
