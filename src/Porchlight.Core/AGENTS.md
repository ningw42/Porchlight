# Layer boundary

- Keep shell logic and settings on safe `net10.0`, independent of WinUI, WinRT and `SynchronizationContext`.
- Use only `Porchlight.Multiplexer` for backend interaction. Keep discovery, transport and backend-specific state in the adapter.

# Program icons

- Match canonical IDs before aliases, ignoring case. Keep all spellings unique, including shell executables under `shell`. Only the generated font and glyph map own codepoints.
- Pair Dark and Light tints (at least 4.5:1 against `#2C2C2C` and `#F3F3F3` respectively) or omit both for inherited foreground.
- For artwork or catalog changes, follow [Updating program icons](ProgramIcons/README.md).

# Terminal output and hyperlinks

- Decode UTF-8 per terminal view in `Utf8TerminalOutput` before `CursorBlinkStream`; flush partial scalars only on `EndOfStream`. Apply renderer-local blink at safe VT boundaries in the same synchronous buffer; newer program cursor choices win.
- Coalesce program clipboard writes per pane and let an explicit user copy supersede queued text.
- Resolve hyperlinks without filesystem I/O: validate `http(s)://` with `Uri` on any machine, lexically normalize strict-UTF-8 `file://` paths within the original Local Windows drive (rejecting DOS devices) or named `wsl.localhost` / `wsl$` share root, and ignore missing paths or `Win32Exception` shell-launch failures.

# Window operations and shortcuts

- Implement each user-invocable main-window operation once in `WindowOperations` ([ADR-0003](../../docs/adr/0003-window-operations.md)). Binding an existing operation takes one `ShortcutActions` entry and tests.
- Keep gesture matching and repeat suppression in `WindowShortcuts`. Preserve modifier sides until AltGr filtering. Pass typing and IME keys through; consume matched repeats and unavailable actions.
- Apply navigation before dismissing Backstage so the outgoing pane stays covered.
- Group Backstage only for spaces with an unfiltered origin pane. Show the selected pane first, then other panes in tab order and Orphans last. Within each group or ungrouped scope, project live families in depth-first preorder before filtering, preserving adapter order among roots and siblings.
- Step a card’s scope down in place (`Agent -> Space -> Machine`). An open switcher keeps its scope when its agent stops reporting; the next invocation uses the nearest surviving origin.

# Window navigation

- Drive each window’s `WindowSelection` only from multiplexer snapshots. Remember tabs by space and focused pane sessions by tab, scoped to the owning machine. A new machine incarnation forgets both.
- Resolve next/previous from the observed tab strip, global space order or agent roster (including collapsed groups), then call the exact operation. Only explicit targets can reselect; a relative no-op preserves launch handoff and Backstage.
- Anchor agent navigation on the focused session. If absent from the roster, enter at the requested end. Follow the resolved session’s current placement even if it stops reporting.
- Wait on the pinned launch target, not unrelated machines. An exact miss never chooses a substitute. Browse enters the scope without a pane or card.
- Suspend the destination across drops. Renew a terminal view across a coalesced reconnect. A live timeout fallback ends recovery: follow its placement without redirecting input. Navigation supersedes recovery.
- Fold every cursor revision on the window thread. Stamp create, close and reconnect replies with the current revision, apply them after that revision and evaluate deadlines last. Invalidation, timers and replies only wake the window.
- On `WindowSelection` disposal, keep the last observed `Snapshot` readable. Release the cursor, publisher, wake callback and queued replies so later revisions can be collected.
- Track reconnect requests by machine, independent of navigation, Backstage and other requests. Wake on replies even without a revision. Show refusals independently of other machines’ stream loss. Keep them across unrelated revisions and target removal; restore guidance when the target or selected machine’s health or guidance changes. Let snapshots alone restore a suspended destination.
- Keep startup/reconnect settling and 10s launch and per-tab close feedback independent. Feedback never cancels a request.
- Explicit navigation, including opening a Backstage card, disarms automatic selection and launch feedback without releasing the creation slot. A picker or catalog reconciliation does neither.
- Recheck the confirmed tab in its requested destination. Select its first pane and expand the owning machine only for a new space.

# Tab close and exit

- Track closes by tab, independent of the displayed pane or strip. Use only the current or captured single-pane display locator, otherwise “this tab”. Never replace a tab’s stream loss with a late close refusal for that tab.
- Follow only after tab removal and either accepted close or confirmed exit. Keep the outgoing slot, then prefer occupied spaces below or above in the last same-machine order. A settled or recovered empty space cancels the jump.
- Revoke on navigation, route loss, a pending move, creation, live disownment or unaccepted stream loss. Preserve a released terminal view’s token for a crossing exit or detach diagnostic.
- Prefer the nearest surviving split sibling, but wait for a pending tab close before mounting it.

# Agents and notifications

- Keep rules and delivery in `NotificationCenter`. Watch the active main window’s uncovered ready pane synchronously before draining. Settings can keep the app foreground without watching; minimizing the main window behind Settings backgrounds it. Settle deactivations for one turn.
- Leave the outbox undrained until settings load. Fold every startup revision so only uninterrupted background attention stays silent on return. Drop the cursor on load, disconnect or disposal.
- Apply retractions before revealing hidden cards. Mirror background arrivals even for the viewed pane. Chime once per foreground batch (audible `NeedsInput` before audible `Done`); never chime for a reveal or activation backlog.
- Serialize batches, edits and clicks FIFO on the owner thread across re-entry and failures. Retry failed renders independently of toast withdrawal. Validate clicks against current placement, dismiss by notice instance and seal delivery on `Ended`.

# Settings

- Fail closed on invalid storage paths or unexpected zero-buffer `GetCurrentPackageFullName` results; create directories lazily on write, replace files atomically while preserving TOML formatting and comments, isolate per-section decode failures, and block writes on unreadable or syntax-invalid files unless broken notification or shortcut table bodies can be isolated losslessly from a valid remainder.
- Keep `[shortcuts]` sparse: omitted or empty inherits, `"none"` unbinds, a chord overrides. File overrides shadow untouched defaults, never each other; interactive edits cannot take an effective chord.
- Resolve fields in order—defaults -> `SettingsStore` -> CLI overrides -> in-window edits—keeping persisted scheme names ASCII-stable, keeping imported `--wt-scheme` colors distinct even when names match built-ins, and never reconstructing persisted state from resolved options.
- Project only scheme foreground, background and cursor into multiplexer display colors. Keep measured physical cells per view. Coalesce synchronous measurements during reload and publish the final changed snapshot before blink, using the previous colors if reload fails.
- Reapply an explicit cursor-blink preference on scheme change while leaving program-controlled blink untouched, and compare only rendered values in `RendersSamePreviewAs`.

# Guides

- For unit tests and real-core scripts, see [Testing Porchlight](../../tests/TESTING.md).
- For build prerequisites and launch flags, see [Build and launch](../../build-and-run.md).
