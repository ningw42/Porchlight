# Invariants

## Window and catalog

- Route main-window commands through [shared window operations](../../docs/adr/0003-window-operations.md). Terminal input, native gestures and Settings edits stay local. Rendering must not trigger another command.
- Apply each transition once, from one snapshot. Preserve adapter order within groups and key controls by opaque IDs, never labels or positions. A rename must not remount a terminal, steal focus or reset expansion.
- Keep notices independent of view changes. Sidebar feedback must not evict a pane or hide persistent warnings. Pending reconnects do not change health.

## Terminal lifetime

- Key views by session, not tab. Closing the window detaches; closing a tab requests termination. Trust the attachment outcome: detach is silent, and loss of a stream or placement is not proof of exit.
- Hidden views must not resize the session. Ignore program requests to resize the window. Report measured physical cells, never font points.
- Cover the pane continuously across Backstage switches, including an exited card. Preserve trailing output. Restore focus only if the user has not moved it during the handoff.
- At retirement, block gestures but finish admitted output and any exit flush. Show disconnect immediately; join retiring views and the multiplexer at shutdown.

## Privacy and OS actions

- Keep terminal titles, raw link targets, terminal I/O and clipboard contents out of OS notices, diagnostic recordings, status and logs. Scope toast activation and cleanup to this instance.
- Read the clipboard only for user paste. Drop unfocused OSC 52 writes on arrival; recheck focus, view eligibility and default-off permission at delivery.
- Recheck hyperlink eligibility at delivery. Apply [link policy](../../build-and-run.md#clipboard-and-hyperlinks) to the execution machine, not the origin. Show the execution machine when they differ.

# Current decisions

## Startup and builds

- Validate all arguments before touching storage or notifications. Keep `--pipe` and adapter selection in `App.HerdrCore.cs`. Open once per window.
- Isolate restore assets by platform before SDK evaluation. `MultiplexerFixture` also needs separate assets because it replaces the adapter and chassis detection.
- For [cross-builds](../../build-and-run.md#run-a-development-build), select host and target tools separately.
- Allow browsing while settings load. Publish launch colors even on an unchanged first resolution and on system theme changes. Wait for initial settings before mounting views, enabling creation or opening Settings.

## Input and catalog updates

- Share one `WH_GETMESSAGE` hook per UI thread. Intercept only removed keydowns in the target HWND subtree before translation. Start unbound, suspend for non-tooltip popups and unhook synchronously on shutdown.
- Coalesce [selection wakes](../Porchlight.Core/AGENTS.md#window-navigation) on `CatalogRefreshQueue`. Dispose selection when refresh stops and drop late callbacks.
- Use the first pane for tab icons and each pane’s own session for breadcrumbs. Resolve agent fallbacks from the same revision.
- Retain expansion when an agent group empties. Append opaque IDs verbatim to automation prefixes.

## Backstage picker

- Use one [Backstage projection](../Porchlight.Core/AGENTS.md#backstage) for decks and switchers. Distinguish the open card from the picker target. Only real pointer movement should retarget on hover, not scrolling, filtering or resize.
- Retire the old card view before mounting another. Preserve the picker across resize dismissal while its source survives. Dismiss explicitly before restoring focus. With no picker, pass Escape and unbound Alt+Left to the card.

## Warm views and handoff

- Switch warm panes in one XAML turn. Keep display facts current while hidden and settle layout before revealing. A renewal replaces even a matching warm view.
- Evict missing hidden views silently. The displayed view can outlive its tab for trailing output. Retain its `TerminalViewToken` through release and publish the empty strip before reporting the attachment outcome.
- Capture native focus before asynchronous handoffs so XAML fallback is not mistaken for navigation. Suspend notification watching before hiding the displayed pane, not when evicting hidden ones.

## TermControl interop

- Until [cutover](../../docs/roadmaps/terminal-surface.md), `PaneConnection` distinguishes synchronous VT replies from user input. Hidden and covered views forward only replies.
- Keep `TermControl` and `ControlCore` in C++/WinRT. Focus queries, event senders and `OriginalSource` can create managed wrappers. Forward scalar state or host markers; keep asynchronous paste targets weak.
- Confine renderer settings to `ControlSettings` and `Native/`. Allocate WinRT font maps in C++. Subscribe to physical cell changes before parenting can start the connection; revoke with focus handlers on failure or close.
- Reload in place, preserving per-view wheel zoom unless font size changed. Stage sidebar resizes because the panel has no present fence. Close native controls on the UI thread after output and blink callbacks finish.

## WinUI lifetime and chrome

- Set physical window bounds before first layout to avoid false sidebar collapse. Attach `TitleBarFrame` for extended title bars on mixed-DPI displays. Configure chrome and theme before activation.
- Keep Settings modeless and unowned. Close it explicitly at shutdown; flush settings independently of window cancellation.
- On secondary windows, revoke handlers and avoid window-root `x:Bind` because [WinUI retains closed-window handlers](https://github.com/microsoft/microsoft-ui-xaml/pull/11734).
- Guard theme changes against synchronous re-entry. Use a solid composition brush without a backdrop and theme dictionaries for brush aliases. High Contrast can change without `ActualThemeChanged`; let icons inherit foreground there.
- Use `ReflowExpander` for animated layout. Avoid subclassing Toolkit `Segmented`: its template requires the exact ancestor type.
- `TabView` copies icons. Replace them only on glyph or tint changes.
- For chrome, pane or Settings changes, select the relevant [desktop smoke suites](../../tests/TESTING.md#suite-selection).

## Notifications

- Strip orphan toast activation arguments and prefer a clean relaunch: the SDK reads the raw command line and can consume the first live click.
- Create the [deferred center](../Porchlight.Core/AGENTS.md#notifications) before loading settings. Report activation, minimization, card coverage (not picker visibility) and the ready, non-retiring pane.
- Freeze the pressed notice through pointer activation, capture and release dispatch, even on drag-out.
- On a background click, attempt exact navigation before bringing the window forward so activation cannot mark the outgoing pane seen. Still restore the window if the target is unavailable.
- Register on first background toast. Serialize best-effort OS calls off the UI thread and retry group cleanup on shutdown. Play sounds independently; preview only deliberate sound changes or play clicks.
