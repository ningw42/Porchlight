# Layer boundary and safety

- Keep `Porchlight.Core` on plain `net10.0` without WinRT, WinUI, or `SynchronizationContext`; Core callbacks and events (`onStarting`, `CatalogChanged`, attachment output) fire off the UI thread.
- Keep `CoreException` and disconnect diagnostics strictly client-authored—never surface raw stderr, RPC errors, OS messages, or terminal bytes.
- Retain only structured agent status fields in the catalog; drop command lines (`argv`) and free-form report messages or titles at ingestion.

# Gateway startup and routing

- Keep startup deadlines independent of teardown. Register configuration reads, helpers, process acquisition and probe readers for the adapter to join on disposal. Bind the initial catalog before the session reader starts.
- Cold-start `herdr-core` only when a discovered same-user local pipe (`\\.\pipe\`, `CurrentUserOnly`) is confirmed absent. Explicit pipes, busy pipes (after a short retry), invalid `HC_SESSION` or consulted `config.toml` files (including duplicate keys), and any failure after connecting fail closed.
- Probe only fully-qualified candidates. Own the entire `--version` tree in a private kill-on-close job from process creation through completion, even if a shim exits first or the start is abandoned.
- Start `connect` outside the probe job with the unmodified environment and immediate stdin EOF. On abort, stop only the direct starter so detached daemons survive. For both commands, inherit only their standard handles and never wait for inherited stdio on cancellation (`OperationCanceledException`).
- Resolve inbound terminal and `parent` addresses through the confirmed roster to `TerminalRef(MachineId, LocalId)`. Bare `tN` names Local; an ID or alias can qualify any machine, including Local. Reject ambiguous rosters.
- Keep startup `ResolveAddress` alias-only for remotes and bare for Local. Display the execution machine’s current alias.
- Pin `terminal.*`, `machine.exec` and `doc.*` requests to remote IDs, omit `on` on Local, and validate attach grants against the requested or current alias of that ID. Inbound `doc` events identify remotes by alias.
- Retain layouts by machine ID across connected renames. Cache checkout names by machine ID and folder only while the folder stays visible.
- Run one `MachineWatch` request at a time: poll after 1s while any machine is `connecting`, 10s otherwise. Credit the subscription frame before checking immediately on `missed`, bound remote `removed`, or a new unbound/offline alias edge. Coalesce unresolved hints into one follow-up; viewer activity never polls.
- Confirm only observations consumed before dispatch. Even a same-sequence `missed` is newer than an outstanding listing. Hold missing or removed mirrors until confirmation.
- Batch alias moves before releasing buffered arrivals. Only the obsolete alias consumes a rename’s removal echo. A split echo gets until the next scheduled check, not an extra RPC.
- Snapshot omissions apply only to the missing spelling. An explicit exit or confirmed removal ends the session across confirmed spellings. Match buffered arrivals to their owner after alias moves; discard only that session’s pre-exit arrivals.
- Preserve placement, Backstage lineage, attachments, probes and agent turns across renames. On removal or reassignment, retire confirmed records and sever parent links under both alias and ID. Project only available machines’ terminals and detach leases when their routes drop.

# Attachments, streams, and hyperlinks

- Multiplex one `Workspace` attachment per visited Root plus at most one `Auxiliary` Backstage attachment, each pinned to its execution machine ID; preserve per-attachment write order and merge granted channels without blocking on pending grants.
- `TerminalAttachment` owns its credit-bounded drain and completion. Render off `ReadLoop`, credit original UTF-8 wire bytes after delivery (including hidden Roots), and complete only after callbacks return. Serialize callback admission and revocation under the `CoreSession` gate.
- On gateway loss, discard queued output, clear the live catalog and retract alerts before signaling `GatewayEnded`. Only `CoreSession.Completion` and `DisposeAsync()` join all renderers.
- Drain trailing output and flush UTF-8 before completing a confirmed exit. Report an interrupted drain as disconnected. Preserve an earlier renderer retirement result across late `CLOSE` or session teardown.
- If local detach precedes `CLOSE`, discard queued output instead of starting an exit drain. Honor a crossing process exit or an empty `LocalDetach` acknowledgment.
- Send `CLOSE` across granted channels on shutdown; while another viewer needs the pipe, retire a timed-out renderer but keep its channel slot reserved until refusal or `CLOSE` so late frames or grants cannot crash `ReadLoop` or replay input.
- Reserve `EndKind.Exited` for confirmed `"exited"` or `"killed"` and require both `hello` and `terminal.attach` before sending `automatic_input`.
- Keep cursor blink renderer-local at safe VT boundaries inside a single synchronous output buffer, with newer program cursor choices taking precedence.
- Coalesce program clipboard writes per pane and let an explicit user copy supersede queued text.
- Resolve hyperlinks without filesystem I/O: validate `http(s)://` with `Uri` on any machine, lexically normalize strict-UTF-8 `file://` paths within the original Local Windows drive (rejecting DOS devices) or named `wsl.localhost` / `wsl$` share root, and ignore missing paths or `Win32Exception` shell-launch failures.

# Catalog subscription

- Bind at most one adapter per live session. Capture directory, agents and capabilities together under `gate`, including every watch reversal. Publish outside the gate.
- During catalog replacement, suppress detach-driven captures until the ledger matches the new directory. Never pair new placements with old agents.
- With an adapter bound, confirm shell creation only after publishing the matching directory. A launch reply can race an intermediate placement inside a batch.
- Run every captured publisher outside the gate, including on final detach. Clear the subscriber and capture the disconnect diagnostic with the empty catalog before `GatewayEnded`. A projection fault during the flush overrides a graceful detach.

# Catalog, layouts, and handoff

- Project one record per `TerminalRef` and apply the same rule when merging rename sources: newest full record wins; a tie never promotes a child to a Root.
- Partition owned live terminals strictly by `parent`: `parent == null` placed or `porchlight.space`-labelled terminals are Root tabs; `parent != null` is always Backstage and never persisted or supervised.
- Launch new shells with `no_parent: true` and `porchlight.space`, confirm both reply and placement within 30s, and retry only a confirmed spawn failure.
- Project live Backstage descendants outward from placed Root origins across session-seen `lineage` (mapping malformed non-string `parent` JSON to `""`, never `null`), collapsing non-live and unavailable-machine hops into the origin’s finest surviving container (`Root -> Space -> Origin`) while routing attachments by execution machine.
- Keep one `porchlight` document request in flight per machine without blocking close: store bare local `tN` IDs, let first saved placement win, preserve unknown JSON fields, and reject duplicate keys.
- Treat only `version: 0, value: null` as unwritten, block writes after invalid/refused/unsupported-schema reads or non-conflict write failures until a valid read, and rebase live appends and confirmed removals on `conflict`.
- Append live Roots before pruning confirmed dead IDs (`exited`, `killed`, `not_found` via `terminal.get`), keep `holder_lost` and offline tabs retained until cleared by `doc.get`, `Resync`, or machine catalog activity, and protect pending launches.
- Reject UNC folders, save `""` (never local `%USERPROFILE%`) when a remote space’s initial folder is unknown, and run `git -C` via `machine.exec` as an `argv` vector without a shell or target `cwd` (skipping Local `home`).
- Use OSC terminal titles only for active agents whose tab is unnamed or named after their program.
- Publish placements from the reader under `CoreSession.gate` via volatile references and decide handoffs on the window thread: follow only after catalog removal **and** a confirmed exit or accepted `terminal.kill`, preferring the vacated slot, last tab, then surviving spaces below/above on the same machine.
- Revoke pending handoffs on navigation, gateway loss, pending creation, space move, live disownment (even after an accepted kill), or unaccepted stream loss, and cancel space handoff if a pending-prune space settles before repaint.

# Window navigation

- Drive each window’s `WorkspaceSelection` only from multiplexer snapshots. Remember tabs by space and focused pane sessions by tab, scoped to the owning machine. A new machine incarnation forgets both.
- Wait on the pinned launch target, not unrelated machines. An exact miss never chooses a substitute. Browse enters the scope without a pane or card.
- Suspend the destination across drops. Renew a viewer across a coalesced reconnect. A live timeout fallback ends recovery: follow its placement without redirecting input. Navigation supersedes recovery.
- Own one settling deadline per window. Its callback only requests a refresh; recheck elapsed time and the latest snapshot on the window thread.

# Agents and notifications

- Classify continuity in `TerminalCatalog` and publish all confirmed `TerminalRef` outcomes with the directory under one gate. A restart breaks continuity even with an identical report; only a changed rename mirror needs a silent resync. Keep turn timers, alerts and read history in `AgentLedger`. If a turn expires during a hold, deliver it only after continuity is confirmed.
- Supervise only placed Root (`parent == null`) reporting terminals for `Agents`, attention, notifications, and coalesced per-terminal `porchlight.seen` writes (respecting lower shared watermarks as unread and falling back to local read history when absent).
- Treat snapshots, resyncs, replacements, and newly connected routes as silent baselines, hold `working -> idle` briefly for the matching `turn` event, and re-validate `Watch` under `gate` against an uncovered, live `Workspace` lease.
- Keep notification rules out of the ledger, attention and `porchlight.seen`. Drain deliveries and edits FIFO on the owner thread across re-entrant callbacks and failures. Track cards (including hidden ones) and toasts until the channel accepts removal; tightening withdraws affected notices, enabling never replays.
- Mirror background arrivals including the ready pane. Chime once per foreground batch (audible `NeedsInput` over audible `Done`; silent on activation backlogs and tab switches). `None` mutes audio only.

# Settings

- Fail closed on invalid storage paths or unexpected zero-buffer `GetCurrentPackageFullName` results; create directories lazily on write, replace files atomically while preserving TOML formatting and comments, isolate per-section decode failures, and block writes on unreadable or syntax-invalid files unless broken notification table bodies can be isolated losslessly from a valid remainder.
- Resolve fields in order—defaults -> `SettingsStore` -> CLI overrides -> in-window edits—keeping persisted scheme names ASCII-stable, keeping imported `--wt-scheme` colors distinct even when names match built-ins, and never reconstructing persisted state from resolved options.
- Reapply an explicit cursor-blink preference on scheme change while leaving program-controlled blink untouched, and compare only rendered values in `RendersSamePreviewAs`.

# Guides

- For unit tests and real-core scripts, see [Testing Porchlight](../../tests/TESTING.md).
- For build prerequisites and launch flags, see [Build and launch](../../build-and-run.md).
