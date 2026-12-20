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

- Reserve one attachment slot per placed terminal and one shared Backstage slot under the session gate. Only Backstage attachments have an origin machine ID. Pin the execution route by ID and track the current Backstage origin across resyncs. Losing either route is silent, even on a stale attach; disowning a live session on connected machines is unavailable.
- Preserve per-attachment command order across grants. Send `automatic_input` only when both `hello` and `terminal.attach` negotiated it.
- Serialize output admission and revocation under the session gate. Drain raw VT off `ReadLoop`; count the in-flight frame against the 256 KiB window until `Write` returns.
- On gateway loss, discard queued output, clear the live catalog and retract alerts before signaling `GatewayEnded`. Only `CoreSession.Completion` and `DisposeAsync()` join all renderers.
- Drain trailing output and call `EndOfStream` only for `exited` or `killed`. An interrupted drain disconnects; a late callback failure cannot override an earlier retirement.
- If detach precedes `CLOSE`, discard queued output. An empty acknowledgment confirms the recorded detach cause; honor a crossing exit, refusal or disconnect.
- Send `CLOSE` across granted channels on shutdown; while another viewer needs the pipe, retire a timed-out renderer but keep its channel slot reserved until refusal or `CLOSE` so late frames or grants cannot crash `ReadLoop` or replay input.
- Decode UTF-8 per view in `TermControlOutput` before `CursorBlinkStream`; flush partial scalars only on `EndOfStream`. Apply renderer-local blink at safe VT boundaries in the same synchronous buffer; newer program cursor choices win.
- Coalesce program clipboard writes per pane and let an explicit user copy supersede queued text.
- Resolve hyperlinks without filesystem I/O: validate `http(s)://` with `Uri` on any machine, lexically normalize strict-UTF-8 `file://` paths within the original Local Windows drive (rejecting DOS devices) or named `wsl.localhost` / `wsl$` share root, and ignore missing paths or `Win32Exception` shell-launch failures.

# Catalog subscription

- Bind at most one adapter to the subscription baseline before replaying buffered event frames through the reader.
- Capture directory, agents and capabilities together under `gate` on each update and watch reversal. Also capture when `Watch` retracts a delivered prompt even if its row stays `NeedsInput`.
- Flush reader publications FIFO outside the gate after each frame, even if a later line fails to parse.
- Mark a lost Root disowned only on the transition that removes it while it remains live on an available route. Exclude Backstage moves.
- During catalog replacement, suppress detach-driven captures until the ledger matches the new directory. Never pair new placements with old agents.
- With an adapter bound, confirm shell creation only after publishing the matching directory. A launch reply can race an intermediate placement inside a batch.
- Run every captured publisher outside the gate, including on final detach. Clear the subscriber and capture the disconnect diagnostic with the empty catalog before `GatewayEnded`. A projection fault during the flush overrides a graceful detach.

# Catalog, layouts, and handoff

- Project one record per `TerminalRef` and apply the same rule when merging rename sources: newest full record wins; a tie never promotes a child to a Root.
- Partition owned live terminals strictly by `parent`: `parent == null` placed or `porchlight.space`-labelled terminals are Root tabs; `parent != null` is always Backstage and never persisted or supervised.
- Keep one `terminal.kill` slot independent of launches. Check shutdown, capability, then live route under `gate`. A non-object success result disconnects with the slot still pending; cancel crossing mutation replies during shutdown.
- Hold one launch slot through reply and up to 30s of placement confirmation. Pin the machine ID and `porchlight.space` label with `no_parent: true`; retry a followed folder at home only on definite spawn failure.
- Project live Backstage descendants outward from placed Root origins across session-seen `lineage` (mapping malformed non-string `parent` JSON to `""`, never `null`), collapsing non-live and unavailable-machine hops into the origin’s finest surviving container (`Root -> Space -> Origin`) while routing attachments by execution machine.
- Keep one `porchlight` document request in flight per machine without blocking close: store bare local `tN` IDs, let first saved placement win, preserve unknown JSON fields, and reject duplicate keys.
- Treat only `version: 0, value: null` as unwritten, block writes after invalid/refused/unsupported-schema reads or non-conflict write failures until a valid read, and rebase live appends and confirmed removals on `conflict`.
- Append live Roots before pruning confirmed dead IDs (`exited`, `killed`, `not_found` via `terminal.get`), keep `holder_lost` and offline tabs retained until cleared by `doc.get`, `Resync`, or machine catalog activity, and protect pending launches.
- Reject UNC folders, save `""` (never local `%USERPROFILE%`) when a remote space’s initial folder is unknown, and run `git -C` via `machine.exec` as an `argv` vector without a shell or target `cwd` (skipping Local `home`).
- Use OSC terminal titles only for active agents whose tab is unnamed or named after their program.

# Window navigation

- Drive each window’s `WorkspaceSelection` only from multiplexer snapshots. Remember tabs by space and focused pane sessions by tab, scoped to the owning machine. A new machine incarnation forgets both.
- Wait on the pinned launch target, not unrelated machines. An exact miss never chooses a substitute. Browse enters the scope without a pane or card.
- Suspend the destination across drops. Renew a viewer across a coalesced reconnect. A live timeout fallback ends recovery: follow its placement without redirecting input. Navigation supersedes recovery.
- Fold every cursor revision on the window thread. Stamp create and close replies with the current revision, apply them after that revision and evaluate deadlines last. Invalidation, timers and replies only wake the window.
- Keep startup/reconnect settling and 10s launch and per-tab close feedback independent. Feedback never cancels a request.
- Explicit navigation, including opening a Backstage card, disarms automatic selection and launch feedback without releasing the creation slot. A picker or catalog reconciliation does neither.
- Recheck the confirmed tab in its requested destination. Select its first pane and expand the owning machine only for a new space.

# Tab close and exit

- Track closes by tab, independent of the displayed pane or strip. Use only the current or captured single-pane display locator, otherwise “this tab”. Never replace stream loss with a late refusal.
- Follow only after tab removal and either accepted close or confirmed exit. Keep the outgoing slot, then prefer occupied spaces below or above in the last same-machine order. A settled or recovered empty space cancels the jump.
- Revoke on navigation, route loss, a pending move, creation, live disownment or unaccepted stream loss. Preserve a released viewer’s token for a crossing exit or detach diagnostic.
- Prefer the nearest surviving split sibling, but wait for a pending tab close before mounting it.

# Agents and notifications

- Classify continuity in `TerminalCatalog` and publish all confirmed `TerminalRef` outcomes with the directory under one gate. A restart breaks continuity even with an identical report; only a changed rename mirror needs a silent resync. Keep turn timers, alerts and read history in `AgentLedger`. If a turn expires during a hold, deliver it only after continuity is confirmed.
- Supervise only placed Root (`parent == null`) reporting terminals for `Agents`, attention, notifications, and coalesced per-terminal `porchlight.seen` writes (respecting lower shared watermarks as unread and falling back to local read history when absent).
- Treat snapshots, resyncs, replacements, and newly connected routes as silent baselines, hold `working -> idle` briefly for the matching `turn` event, and re-validate `Watch` under `gate` against an uncovered, live workspace lease.
- Keep rules and delivery in `NotificationCenter`, not the ledger. Watch the active main window’s uncovered ready pane synchronously before draining. Settings can keep the app foreground without watching; minimizing the main window behind Settings backgrounds it. Settle deactivations for one turn.
- Leave the outbox undrained until settings load. Fold every startup revision so only uninterrupted background attention stays silent on return. Drop the cursor on load, disconnect or disposal.
- Apply retractions before revealing hidden cards. Mirror background arrivals even for the viewed pane. Chime once per foreground batch (audible `NeedsInput` before audible `Done`); never chime for a reveal or activation backlog.
- Serialize batches, edits and clicks FIFO on the owner thread across re-entry and failures. Retry failed renders independently of toast withdrawal. Validate clicks against current placement, dismiss by notice instance and seal delivery on `Ended`.

# Settings

- Fail closed on invalid storage paths or unexpected zero-buffer `GetCurrentPackageFullName` results; create directories lazily on write, replace files atomically while preserving TOML formatting and comments, isolate per-section decode failures, and block writes on unreadable or syntax-invalid files unless broken notification table bodies can be isolated losslessly from a valid remainder.
- Resolve fields in order—defaults -> `SettingsStore` -> CLI overrides -> in-window edits—keeping persisted scheme names ASCII-stable, keeping imported `--wt-scheme` colors distinct even when names match built-ins, and never reconstructing persisted state from resolved options.
- Reapply an explicit cursor-blink preference on scheme change while leaving program-controlled blink untouched, and compare only rendered values in `RendersSamePreviewAs`.

# Guides

- For unit tests and real-core scripts, see [Testing Porchlight](../../tests/TESTING.md).
- For build prerequisites and launch flags, see [Build and launch](../../build-and-run.md).
