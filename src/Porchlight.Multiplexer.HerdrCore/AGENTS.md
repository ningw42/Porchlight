# Layer boundary and safety

- Export only `HerdrCoreLaunch` and `HerdrCoreMultiplexer`. Depend on the multiplexer contract, not shell code.
- Keep gateway work and callbacks off the UI thread, without WinUI, WinRT or `SynchronizationContext`.
- Keep `CoreException` and disconnect diagnostics strictly client-authored—never surface raw stderr, RPC errors, OS messages, or terminal bytes.
- Retain only structured agent status fields in the catalog; drop command lines (`argv`) and free-form report messages or titles at ingestion.

# Gateway startup

- Own discovery, cold-start progress, safe startup failures and one `CoreSession` per adapter. Bind launch names once against the first capture. Recheck exact placement against its origin, not every pending layout.
- Keep startup deadlines independent of teardown. Register configuration reads, helpers, process acquisition and probe readers for the adapter to join on disposal. Bind the initial catalog before the session reader starts.
- Cold-start `herdr-core` only when a discovered same-user local pipe (`\\.\pipe\`, `CurrentUserOnly`) is confirmed absent. Explicit pipes, busy pipes (after a short retry), invalid `HC_SESSION` or consulted `config.toml` files (including duplicate keys), and any failure after connecting fail closed.
- Probe only fully-qualified candidates. Own the entire `--version` tree in a private kill-on-close job from process creation through completion, even if a shim exits first or the start is abandoned.
- Start `connect` outside the probe job with the unmodified environment and immediate stdin EOF. On abort, stop only the direct starter so detached daemons survive. For both commands, inherit only their standard handles and never wait for inherited stdio on cancellation (`OperationCanceledException`).

# Identity and routing

- Use core machine IDs, never aliases. The gateway forbids `/` in machine IDs; a space key is `<machine>/<space>` (the space may contain slashes). Tab and session keys are `tab/<machine>/<local>` and `session/<machine>/<local>`. Use these tokens verbatim for automation; only this adapter may interpret them.
- Resolve inbound terminal and `parent` addresses through the confirmed roster to `TerminalRef(MachineId, LocalId)`. Bare `tN` names Local; an ID or alias can qualify any machine, including Local. Reject ambiguous rosters.
- Keep startup `ResolveAddress` alias-only for remotes and bare for Local. Use `herdr-core` names and IDs for routing, never display labels.
- Display the local machine’s Windows DNS hostname with its original casing (`Local` if unavailable or blank). Display each remote machine’s current `herdr-core` alias.
- Pin `terminal.*`, `machine.exec` and `doc.*` requests to remote IDs, omit `on` on Local, and validate attach grants against the requested or current alias of that ID. Inbound `doc` events identify remotes by alias.
- Retain layouts by machine ID across connected renames. Cache checkout names by machine ID and folder only while the folder stays visible.

# Machine reconnect

- Resolve the confirmed remote ID under the session gate. Only `machine.connect` takes the current alias; check support and allow one outstanding attempt per ID. Never restart a connecting or healthy route.
- Request a fresh listing on dispatch and reply, coalescing behind any older listing. Only the listing changes health. If the reply says the dial continues, guard against another attempt through the first post-reply listing. Refuse reassigned IDs and RPC errors safely; malformed replies end the gateway.

# Machine changes

- Run one `MachineWatch` request at a time: poll after 1s while any machine is `connecting` or a reconnect is outstanding, 10s otherwise. Credit the subscription frame before checking immediately on `missed`, bound remote `removed`, or a new unbound/offline alias edge. Coalesce unresolved hints into one follow-up; viewer activity never polls.
- Confirm only observations consumed before dispatch. Even a same-sequence `missed` is newer than an outstanding listing. Hold missing or removed mirrors until confirmation.
- Batch alias moves before releasing buffered arrivals. Only the obsolete alias consumes a rename’s removal echo. A split echo gets until the next scheduled check, not an extra RPC.
- Snapshot omissions apply only to the missing spelling. An explicit exit or confirmed removal ends the session across confirmed spellings. Match buffered arrivals to their owner after alias moves; discard only that session’s pre-exit arrivals.
- Preserve placement, Backstage lineage, attachments, probes and agent turns across renames. On removal or reassignment, retire confirmed records and sever parent links under both alias and ID. Project only available machines’ terminals and detach leases when their routes drop.

# Catalog and layouts

- Preserve directory and ledger order. Project each placed root as one pane, and copy the surviving Backstage links without reconstructing wire ancestry.
- Project one record per `TerminalRef` and apply the same rule when merging rename sources: newest full record wins; a tie never promotes a child to a Root.
- Partition owned live terminals strictly by `parent`: `parent == null` placed or `porchlight.space`-labelled terminals are Root tabs; `parent != null` is always Backstage and never persisted or supervised.
- Project live Backstage descendants outward from placed Root origins across session-seen `lineage` (mapping malformed non-string `parent` JSON to `""`, never `null`), collapsing non-live and unavailable-machine hops into the origin’s finest surviving container (`Root -> Space -> Origin`) while routing attachments by execution machine.
- Keep one `porchlight` document request in flight per machine without blocking close: store bare local `tN` IDs, let first saved placement win, preserve unknown JSON fields, and reject duplicate keys.
- Treat only `version: 0, value: null` as unwritten, block writes after invalid/refused/unsupported-schema reads or non-conflict write failures until a valid read, and rebase live appends and confirmed removals on `conflict`.
- Append live Roots before pruning confirmed dead IDs (`exited`, `killed`, `not_found` via `terminal.get`), keep `holder_lost` and offline tabs retained until cleared by `doc.get`, `Resync`, or machine catalog activity, and protect pending launches.
- Reject UNC folders, save `""` (never local `%USERPROFILE%`) when a remote space’s initial folder is unknown, and run `git -C` via `machine.exec` as an `argv` vector without a shell or target `cwd` (skipping Local `home`).
- Use OSC terminal titles only for active agents whose tab is unnamed or named after their program.

# Creation

- Under the session gate, check shutdown, then `terminal.run` support, then decode the destination. Split space IDs at the first slash in `HerdrCoreMultiplexer`; ignore unrecognized source hints.
- Hold one launch slot through reply and up to 30s of placement confirmation. Pin the machine ID and `porchlight.space` label with `no_parent: true`; retry a followed folder at home only on definite spawn failure, preserving the original launch colors.
- With an adapter bound, confirm shell creation only after publishing the matching directory. A launch reply can race an intermediate placement inside a batch.
- Return confirmed space and tab keys from the pinned route.

# Tab closure

- Decode tab tokens without throwing. Under the session gate, check shutdown, then `terminal.kill` support, then the live placed root and route.
- Keep one kill slot independent of launches until reply or disconnect; never time out or retry. A non-object success result disconnects with the slot still pending. Cancel crossing mutation replies during shutdown.
- Report acceptance without changing placement or attachments.

# Attachments

- Decode session tokens without throwing. Report `Disconnected` for non-live or stopping sessions before rejecting unknown tokens as `Unavailable`.
- Infer the slot and revalidate both routes under the session gate. A published snapshot can already be stale.
- Reserve one attachment slot per placed terminal and one shared Backstage slot under the session gate. Only Backstage attachments have an origin machine ID. Pin the execution route by ID and track the current Backstage origin across resyncs. Losing either route is silent, even on a stale attach; disowning a live session on connected machines is unavailable.
- Preserve per-attachment command order across grants. Send `automatic_input` only when both `hello` and `terminal.attach` negotiated it.
- Seed each lease with its attach display. Queue distinct, complete `FACTS` snapshots under the session gate, retaining known cell pixels when omitted: remote relays replay only the last frame.
- Serialize output admission and revocation under the session gate. Drain raw VT off `ReadLoop`; count the in-flight frame against the 256 KiB window until `Write` returns.
- On gateway loss, discard queued output, clear the live catalog and retract alerts before signaling `GatewayEnded`. Only `CoreSession.Completion` and `DisposeAsync()` join all renderers.
- Drain trailing output and call `EndOfStream` only for `exited` or `killed`. An interrupted drain disconnects; a late callback failure cannot override an earlier retirement.
- Discard queued output on detach. An empty `CLOSE` confirms the recorded cause only after the client issues `CLOSE`; honor a crossing exit, refusal or disconnect.
- Treat an unsolicited empty `CLOSE` as stream loss only on a granted channel with a remote execution machine, regardless of Backstage origin or roster health. Reject it on local or unknown channels.
- Retirement frees the shared Backstage slot for other sessions. Reserve the retired target and its request or channel until refusal, `CLOSE` or gateway teardown.
- A missing `CLOSE` after a granted relay loses its execution route cannot end the catalog, even after the last healthy attachment leaves.
- Send `CLOSE` across granted channels on shutdown. Pending grants and retired attachments never delay pipe closure.

# Agent attention

- Classify continuity in `TerminalCatalog` and publish all confirmed `TerminalRef` outcomes with the directory under one gate. A restart breaks continuity even with an identical report; only a changed rename mirror needs a silent resync. Keep turn timers, alerts and read history in `AgentLedger`. If a turn expires during a hold, deliver it only after continuity is confirmed.
- Supervise only placed Root (`parent == null`) reporting terminals for `Agents`, attention, notifications, and coalesced per-terminal `porchlight.seen` writes (respecting lower shared watermarks as unread and falling back to local read history when absent).
- Treat snapshots, resyncs, replacements, and newly connected routes as silent baselines, hold `working -> idle` briefly for the matching `turn` event, and re-validate `Watch` under the session gate against an uncovered, live workspace lease.
- Keep session token encoding and decoding private. Project ledger arrivals from their captured machine and terminal, not a later catalog.
- Reject default IDs before checking the connection. Forward `Watch` synchronously through `ForCommand().Session`; decode only `session` tokens and pass null for unrecognized tokens to clear the prior watch.
- Read the bound `CoreSession` directly in `DrainAttention`. Return an empty array before binding; unlike the live command target, the bound session retains final retractions for one drain after `Ended` or disposal.

# Catalog subscription and publication

- Subscribe before the initial pull. Bind at most one adapter to the baseline before replaying buffered event frames through the reader.
- Capture directory, agents and capabilities together under the session gate on each update and watch reversal, even within one frame. Also capture when `Watch` retracts a delivered prompt even if its row stays `NeedsInput`.
- Mark a lost Root disowned only on the transition that removes it while it remains live on an available route. Exclude Backstage moves.
- During catalog replacement, suppress detach-driven captures until the ledger matches the new directory. Never pair new placements with old agents.
- Flush every captured publisher outside the session gate, including on final detach. Drain in capture order after each frame, even if a later line fails to parse.
- Serialize timeline publication and the live command target swap under the adapter gate, including startup and shutdown. Signal outside both gates.
- Suppress the command session as soon as disposal starts, even during the first live signal. Ignore `Watch` and reject new attachments and mutations.
- Clear the subscriber and capture the disconnect diagnostic with the empty catalog before `GatewayEnded`.
- Return disconnected create, close and reconnect results only after signaling `Ended` on failure: join startup before binding or `GatewayEnded` afterward, never renderer teardown. While connecting, reject immediately.
- Drain live captures through `Next` before signaling `Ended` and completing the gateway. A projection failure overrides graceful detach. Join publishers and renderers on disposal, not on disconnect.

# Guides

- For unit tests and real-core scripts, see [Testing Porchlight](../../tests/TESTING.md).
- For build prerequisites and launch flags, see [Build and launch](../../build-and-run.md).
