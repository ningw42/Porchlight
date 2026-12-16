# Gateway and routing

- Split local gateway acquisition (`CoreConnector` over the internal `LaunchIo` port and `TimeProvider`) from connected wire-session ownership (`CoreSession.FromConnectedPipeAsync`). Once a pipe connects, handshake failures, protocol mismatches, and later disconnects never fall back to process startup.
- Keep `CoreConnector` stateless across calls and `CoreEndpoint` internal with structural explicit-vs-discovered provenance. Only confirmed absence of a discovered pipe authorizes cold start; explicit `--pipe` overrides, busy pipes, permission denials, and configuration errors fail closed without spawning a helper.
- Locate `herdr-core.exe` then `hc.exe` across normalized absolute `PATH` entries followed by `%LOCALAPPDATA%\Programs\herdr-core` and `%USERPROFILE%\.cargo\bin`, verifying `--version` (`hc ` prefix) before invoking unmodified-environment `connect` with immediate stdin EOF (never injecting a synthetic `HC_SOCKET`).
- Terminate a still-live probe process tree on cancelled or timed-out `--version` probes and abort redirected stdio without awaiting EOF so even an exited wrapper's descendants holding handles never stall teardown. On cancelled or timed-out `connect` starts, terminate only the direct starter child and abort redirected stdio without awaiting EOF so detached `herdr-core` daemons survive and inherited handles never stall teardown. Caller cancellation always overrides phase timeouts and propagates as `OperationCanceledException`.
- Keep `CoreException` strictly client-authored: never leak raw stderr, RPC errors, OS messages, version output, or terminal bytes.
- Open only the selected, same-user local pipe. Route remote aliases through that gateway.
- Make Local usable without waiting for remote routes. While any route is `connecting`, refresh `machine.list` one request at a time; stop when all routes settle or the session closes. Retain layouts and checkout names for unchanged available routes.
- On alias reassignment, discard records confirmed under the old binding. Preserve newer full records: `created`, `restarted` and `missed` can precede a `machine.list` reply. A poll confirms only records published before its request.
- Pin `terminal.run`, `terminal.attach`, `terminal.kill`, and `terminal.get` requests to the owning machine’s stable ID. Require the full terminal address to match on attach; never substitute another target.

# Attachment lifetime and I/O

- The gateway multiplexes one `Workspace` attachment per visited Root `TerminalRef` plus at most one `Auxiliary` Backstage attachment. Pin each to its execution machine ID. Match grants by request ID and streams by unique channel; keep deadlines, decoding and ordered writes per attachment.
- Send CLOSE on every granted channel before waiting on shutdown. While another viewer needs the pipe, retire a timed-out renderer but reserve its slot until refusal or CLOSE; discard late data and close late grants without replaying input.
- Drain each attachment’s output in order off the pipe reader, bounded by its credit window. Credit original bytes only after decoding and rendering, including for hidden Roots. Join in-flight callbacks before completing an attachment.
- Coalesce pending program clipboard writes per pane. Drop unfocused program writes at receipt and check authorization again at UI delivery; an explicit user copy supersedes earlier queued text.
- `CursorBlinkStream` forwards each decoded chunk synchronously. Only renderer-local cursor blink edits wait for a safe VT boundary, including across chunk boundaries; explicit program cursor choices take precedence.
- Distinguish detach, transport loss, and confirmed program exit.
- The control cannot identify input origin. Only writes nested in the same attachment’s synchronous output callback qualify as automatic input, and only if both the handshake and attach reply advertise support. Send all other writes as ordinary input.

# Terminal hyperlinks

- `TerminalHyperlink.Resolve` uses the owning pane’s `IsLocal`, without I/O: explicit HTTP(S) links work on either machine; `file://` links work only on Local, for Windows drives or named `wsl.localhost` / `wsl$` distro shares.
- Percent-decode file segments as strict UTF-8. Normalize dot segments lexically within the original drive or distro root; reject DOS device names on drives.
- `Open` checks file or directory existence only for accepted file targets. A missing path or failed shell launch is silent.

# Spaces and tabs

- Under the session gate, `CoreSession.TrackSelection` installs or clears the window’s `SelectedTabExit`. Each catalog revision publishes the last live placement and the last directory containing its space before repaint; only these volatile references cross threads. All handoff decisions belong to the window thread.
- For a confirmed exit, prefer the tab at the vacated slot, then the last tab. Only if the space disappears, search surviving IDs below it then above it in the outgoing sidebar order. Skip empty spaces and never cross machines.
- Distinguish an empty space awaiting dead-tab checks from a retained one. Settling with a retained or live tab cancels a space handoff even when another catalog revision overtakes the repaint.
- Project the catalog without attaching. Each machine owns a `porchlight` document. Route document requests by stable machine ID for remotes and omit `on` for Local.
- Keep the wire schema in `LayoutDocument`. In schema 1, array order determines sidebar and tab order. Require unique machine-local space IDs and bare local addresses in `terminals[]`. First saved placement wins over duplicates and labels. Preserve unknown properties in place.
- Treat only `version: 0, value: null` as unwritten. Wait for a space before saving. Block writes after invalid or refused reads and non-conflict write failures until a valid read. Never project an unsupported schema; distinguish its update warning from a save failure.
- Keep one document request in flight per machine. On conflict, reapply live appends and confirmed removals to the winning layout. Close without starting reconciliation or waiting for replies.
- With a writable layout and `terminal.get`, check missing saved IDs once per machine and ID until that route changes. Protect pending launches. Only `exited`, `killed` and `not_found` authorize removal. Drop empty spaces after appending live tabs.
- Launch with `no_parent: true` and `porchlight.space`; adopt only parentless (`parent == null`) labelled roots after saved tabs. Never replay a launch to save its position.
- Walk every terminal’s `parent` chain cycle-safely across `live`, `finished`, and session-seen records (including cross-machine `parent` links) to its `parent == null` origin. Ignore cyclic, missing, offline-origin, or unplaced-origin trees.
- Partition owned live terminals on available machines strictly by `parent`: `parent == null` is a root tab in its explicit space; `parent != null` is always Backstage, even if it carries `porchlight.space` or a stale saved ID. Never persist Backstage terminals or count them toward space naming, dead-tab pruning, or space handoff.
- Attribute each live Backstage terminal once to its origin root’s finest surviving container on the origin’s machine: under the live root tab in its space, else under `Closed Terminals` in that space while it remains in `SpacesFor`, else in the origin machine’s Machine Backstage. Collapse `finished` intermediate hops in published paths while routing each terminal’s attachment and locality by its own execution machine.
- If a still-live terminal loses ownership, detach its viewer and revoke its placement. Even an accepted kill cannot turn ownership loss into an exit handoff.
- Name a space from the first live root tab in strip order: checkout, then cwd, then the saved `folder`, then `~`. Save the initial live folder or, on Local, the user’s home if unknown.
- Show one tab per live root terminal. Format every terminal title from the terminal name, embedded program table and live agent title. Never read another client’s documents, labels or program overrides.
- For checkout names, run only the fixed Git lookup on the terminal’s machine. Pass the working directory as an argument without a shell; use the reported folder if lookup is unavailable.

# Reporting agents

- Publish the agent roster against the same directory as the space tree. Only structured OSC status fields belong in the catalog; report messages and report titles never enter session state.
- Publish only root (`parent == null`) reporting terminals as flat `Agents` rows, attention counts, notifications, and `porchlight.seen` targets. Expose each root agent’s live Backstage descendants as a shortcut slice without supervising them.
- Treat snapshots, replacement records, and newly available routes as baselines, not notification edges. Settle a working turn's final status against its following turn number before deciding what was seen.
- Drain coalesced notices oldest first by their latest notification edge, so a burst between UI updates preserves display priority.
- Watch only the displayed, granted workspace attachment while active and uncovered. Clear the watch on an ineligible target, Backstage card open or retirement of that exact attachment. Ending a hidden attachment leaves the displayed one watched. Uncovering alone never sets a watch.
- Watching is local and synchronous. Pin `porchlight.seen` writes to the machine ID and coalesce them per terminal, independently of launch and kill requests.

# Notification routing

- Route on the window’s owner thread. Channels marshal user actions back to that thread; programmatic withdrawal is not a dismissal. Only activation requests navigation, and the center never writes seen labels.
- Finish the current delivery before applying nested callbacks in arrival order. A failed delivery must not strand later callbacks or shutdown.
- Once shutdown is requested, discard pending routing changes and ignore new ones. All disposal callers share one completion for channel cleanup.
- Show other terminals in-app immediately. Becoming ready withdraws an existing notice; later unread arrivals for that pane remain hidden while it is viewed. Use the same eligibility for announcements and chimes: only fresh arrivals for unviewed terminals while already foreground.
- Queue one chime after all cards in an eligible batch, preferring `NeedsInput` over `Done`. Activation backlogs and revealed cards stay silent.
- Mirror background arrivals as toasts even for the ready pane, never as chimes. Track and withdraw only active toasts; returning clears them without touching the cards.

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
