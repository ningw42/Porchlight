# Gateway and routing

- Split local gateway acquisition (`CoreConnector` over the internal `LaunchIo` port and `TimeProvider`) from connected wire-session ownership (`CoreSession.FromConnectedPipeAsync`). Once a pipe connects, handshake failures, protocol mismatches, and later disconnects never fall back to process startup.
- Keep `CoreConnector` stateless across calls and `CoreEndpoint` internal with structural explicit-vs-discovered provenance. Only confirmed absence of a discovered pipe authorizes cold start; explicit `--pipe` overrides, busy pipes, permission denials, and configuration errors fail closed without spawning a helper.
- Locate `herdr-core.exe` then `hc.exe` across normalized absolute `PATH` entries followed by `%LOCALAPPDATA%\Programs\herdr-core` and `%USERPROFILE%\.cargo\bin`, verifying `--version` (`hc ` prefix) before invoking unmodified-environment `connect` with immediate stdin EOF (never injecting a synthetic `HC_SOCKET`).
- Terminate a still-live probe process tree on cancelled or timed-out `--version` probes and abort redirected stdio without awaiting EOF so even an exited wrapper's descendants holding handles never stall teardown. On cancelled or timed-out `connect` starts, terminate only the direct starter child and abort redirected stdio without awaiting EOF so detached `herdr-core` daemons survive and inherited handles never stall teardown. Caller cancellation always overrides phase timeouts and propagates as `OperationCanceledException`.
- Keep `CoreException` strictly client-authored: never leak raw stderr, RPC errors, OS messages, version output, or terminal bytes.
- Open only the selected, same-user local pipe. Route remote aliases through that gateway.
- Make Local usable without waiting for remote routes. While any route is `connecting`, refresh `machine.list` one request at a time; stop when all routes settle or the session closes. Retain layouts and checkout names for unchanged available routes.
- Pin launch, attach and kill requests to the selected machine’s stable ID. Require the full terminal address to match on attach; never substitute another target.

# Attachment lifetime and I/O

- The gateway session owns the catalog. Each attachment owns its decoder and bounded queue of ordered writes.
- Credit original bytes only after the decoder and renderer accept them, not on pipe read.
- Coalesce pending program clipboard writes per pane. Check authorization at UI delivery; an explicit user copy supersedes earlier queued text.
- `CursorBlinkStream` forwards each decoded chunk synchronously. Only renderer-local cursor blink edits wait for a safe VT boundary, including across chunk boundaries; explicit program cursor choices take precedence.
- Distinguish detach, transport loss, and confirmed program exit.
- The control cannot identify input origin. Only writes nested in the same attachment’s synchronous output callback qualify as automatic input, and only if both the handshake and attach reply advertise support. Send all other writes as ordinary input.

# Terminal hyperlinks

- `TerminalHyperlink.Resolve` uses the owning pane’s `IsLocal`, without I/O: explicit HTTP(S) links work on either machine; `file://` links work only on Local, for Windows drives or named `wsl.localhost` / `wsl$` distro shares.
- Percent-decode file segments as strict UTF-8. Normalize dot segments lexically within the original drive or distro root; reject DOS device names on drives.
- `Open` checks file or directory existence only for accepted file targets. A missing path or failed shell launch is silent.

# Spaces and tabs

- Under the session gate, `CoreSession.TrackSelection` installs or clears the window’s `SelectedTabExit`. Each catalog revision publishes its last live placement there before repaint; only that volatile placement crosses threads. All handoff decisions belong to the window thread.
- Project the catalog without attaching. Space IDs are machine-local. Saved membership wins over labels; use the first saved placement of each address, preferring machine-local keys over qualified keys.
- Seed each machine’s tab order from its loaded `herdr-app` document. Within saved tabs show ordinary blocks depth first, then floats. Append unplaced labelled terminals at startup and new arrivals at the right edge; `Unassigned` is never a saved space.
- Save new positions immediately, with one versioned document request per machine. On conflict, read the accepted layout and append live terminals still missing from it. Close without waiting for layout writes; reconnect adopts any positions not saved.
- Show readable layout order even if editing is blocked. Append to the shared tab arrays without interpreting or replacing existing tab contents.
- Launch shells through `terminal.run` with [HerdR’s adoption labels](https://github.com/herdrdev/herdr-app/blob/v0.1.18/defaults/AGENTS.md#L143-L155); saving a position must never replay a launch.
- An unnamed [saved space](https://github.com/herdrdev/herdr-app/blob/v0.1.18/src/model.rs#L268-L280) uses its first ordinary pane’s checkout or cwd, then its saved folder. A provisional labelled space is also unnamed: use the first effective member in strip order, not the label ID. Save its live folder or, on Local, the user’s home if no folder is known.
- Show one tab per live terminal using HerdR’s [tab naming](https://github.com/herdrdev/herdr-app/blob/v0.1.18/defaults/mods/tabs/main.js#L14-L28) rules.
- For checkout names, run only the fixed Git lookup on the terminal’s machine. Pass the working directory as an argument without a shell; use the reported folder if lookup is unavailable.

# Reporting agents

- Publish the agent roster against the same directory as the space tree. Only structured OSC status fields belong in the catalog; report messages and report titles never enter session state.
- Treat snapshots, replacement records, and newly available routes as baselines, not notification edges. Settle a working turn's final status against its following turn number before deciding what was seen.
- Drain coalesced notices oldest first by their latest notification edge, so a burst between UI updates preserves display priority.
- Watching is local and synchronous. Pin shared seen-label writes to the machine ID and coalesce them per terminal, independently of launch and kill requests.

# Notification routing

- Route on the window’s owner thread. Channels marshal user actions back to that thread; programmatic withdrawal is not a dismissal. Only activation requests navigation, and the center never writes seen labels.
- Finish the current delivery before applying nested callbacks in arrival order. A failed delivery must not strand later callbacks or shutdown.
- Once shutdown is requested, discard pending routing changes and ignore new ones. All disposal callers share one completion for channel cleanup.
- Show other terminals in-app immediately. Becoming ready withdraws an existing notice; later unread arrivals for that pane remain hidden while it is viewed. Announce only foreground arrivals, not a catalog backlog drained on activation.
- Mirror background arrivals even for the ready pane. Withdraw only active background notices; returning clears them without touching the cards.

# Settings persistence

- `StorageRoot` holds normalized absolute paths without doing I/O; `null` explicitly means memory-only mode. For `GetCurrentPackageFullName`, use packaged `LocalState` on `ERROR_INSUFFICIENT_BUFFER` and unpackaged `%LOCALAPPDATA%\Porchlight` on `APPMODEL_ERROR_NO_PACKAGE`. Fail closed on any other result.
- `SettingsStore` owns TOML fidelity, debounced atomic replacement, and lazy directory creation. Each domain owns a `SettingsSection<T>` adapter (`Name`, `Decode`, `Encode`, `Defaults`); `SettingsStore` stays section-agnostic.
- Unreadable, invalid-UTF-8, or syntactically invalid files latch writes blocked for the run and never overwrite disk bytes. Per-section decode failures isolate only that section and preserve its raw TOML on disk.
- `SettingsCoordinator` resolves each field in strict order: built-in defaults → persisted `SettingsStore` → explicit CLI launch overrides → deliberate in-window edits. Never reconstruct persisted intent from resolved renderer state.
- Use the official Catppuccin Palette ANSI slots for built-in schemes. Keep their persisted ASCII names stable and use imported Windows Terminal colors verbatim, even when a scheme name matches a built-in.
- Keep WinRT renderer types out of `Porchlight.Core`: use `decimal` for font sizes, `uint` in `0..65535` for OpenType features, ordered string arrays for font families, `CursorShape` for cursors, `ScrollbarVisibility` for scrollbar visibility, `IntenseTextStyle` for SGR 1 intense text rendering, and `WindowBackdrop` for window backdrops.

# Terminal options

- `TerminalOptionsSession` starts with a live pane’s mounted snapshot. Call `ReloadSettings` for control-setting edits; call `SetCursorBlink` only for an explicit blink change or to restore an explicit preference after a scheme change. Retries skip successful calls.
- `TerminalOptions.RendersSamePreviewAs` compares rendered values, including effective blink and palette colors, not behavioral options. Classify each new option in the preview comparison tests.
