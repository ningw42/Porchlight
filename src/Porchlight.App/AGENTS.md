# Build and native boundary

- Isolate MSBuild assets per platform (`obj\$(Platform)\`) before SDK evaluation, and select host vs. target MSVC toolsets separately when cross-compiling.
- Confine `Microsoft.Terminal.Control`/`Core` types and renderer properties to `ControlSettings` and `Native/` (managed connections implement only `ITerminalConnection`), and allocate native WinRT font-feature maps in C++.
- Keep `TermControl` and `ControlCore` in C++/WinRT for UI-thread COM release. Never project them as managed RCWs via senders, focus queries, or old/new focus targets. Handle routed events whose `RoutedEventArgs.OriginalSource` can retain `TermControl` natively; forward only scalar focus state.
- Subscribe to `ControlCore.FontSizeChanged` before parenting the view. Send only physical width and height directly to that mount’s options session, and revoke with focus on failure or close.
- Preserve per-view Ctrl+wheel zoom through unrelated settings reloads. A font-size edit replaces the view’s zoom; never infer physical cell pixels from points.

# Window operations and shortcuts

- Translate mouse, keyboard, automation, menu and future palette input into the same `WindowOperations` calls ([ADR-0003](../../docs/adr/0003-window-operations.md)). Keep control validation and rendering local; never duplicate operation guards, transitions or effect ordering in handlers.
- Share one UI-thread `WH_GETMESSAGE` hook across main windows. Only consume removed keydowns for the target HWND subtree, before character translation. Leave keyups and other windows alone; detach synchronously before shutdown.
- Start with empty bindings until settings resolve. Suspend for open XAML popups except tooltips. Pass only scalar gestures to Core; use the native terminal focus marker, never routed key events or managed `TermControl` projections (#113).

# Live catalog

- Coalesce selection wakes on `CatalogRefreshQueue`. Apply each `WindowTransition` once, rendering the tree, tabs, Backstage, Agents, capabilities and warning from its snapshot.
- Resolve tab icons from `Layout.FirstPane()` and pane breadcrumbs from their own session. Use the same snapshot’s `Agents` membership for both fallbacks.
- Preserve adapter order and copy. Key groups, rows and tabs by opaque machine, space and tab IDs; use session IDs for agents and Backstage links. Append ID values verbatim to automation prefixes.
- Order Agents groups by triage priority and preserve adapter order within each group. Keep expansion per status for the window lifetime, including when a group empties.
- Render Backstage from the same [scoped projection](../Porchlight.Core/AGENTS.md#window-operations-and-shortcuts) for every deck and card switcher. Draw connectors per row so list recycling never requires a mounted parent.

# Terminal views, selection, and focus

- Key active, warm and retiring views by opaque terminal session ID. Mount panes and Backstage cards through the same `IMultiplexer.Attach` path.
- Route user navigation from spaces, tabs, agents and breadcrumbs through `WindowOperations` with opaque IDs. Post [WindowSelection](../Porchlight.Core/AGENTS.md#window-navigation) wakes to the snapshot queue and dispose it when stopping refreshes.
- Apply terminal view and notice transitions independently. Keep the terminal view mounted for sidebar feedback and evict even a matching warm view on `Renew`. A local detach must not replace offline guidance; report a disowned terminal session on a connected machine.
- Show Reconnect from `MachineSnapshot.IsReconnectEligible`; use `WindowOperations` for per-machine enablement and invocation. Preserve header geometry, expansion, selection and open cards; pending requests never drive health indicators.
- Reuse machine groups by ID. Move a renamed group only when it crosses another surviving group so focus and expansion survive in-place updates. Renames update mounted pane and Backstage labels without replacing their views.
- Mount one `TerminalViewHost` per visited pane on first selection and switch warm views synchronously in one XAML turn. Forward display changes even while hidden. Suppress `Resize` while hidden and call `UpdateLayout()` before un-hiding so hidden font or DPI edits never send collapsed grids.
- When the displayed pane disappears, keep its terminal view mounted for trailing output until attachment completion, a tab-close handoff, space removal or navigation. Evict hidden views silently when their panes disappear.
- Keep the covered pane disabled behind the Backstage veil, even after exit. Finish retiring an outgoing card view before mounting the next.
- Keep the same picker active through WinUI resize dismissals while its source survives. Complete explicit dismissal synchronously so focus restoration cannot run past shutdown.
- Close only an open picker on `Escape`; pass `Escape` and unbound `Alt+Left` straight to the Backstage terminal when the picker is closed. Allow nested synchronous VT replies on hidden and covered views while dropping user input.
- Trust `AttachmentEnd`: keep detach silent through space prune, report unavailable or disconnected streams without inferring exit, and retain an exited card until dismissed. Capture focus before close/prune/attach awaits so XAML fallback is not mistaken for navigation.
- Route user requests to create spaces or tabs and close tabs through `WindowOperations`. Expand a confirmed space after rendering machine groups. Leave keyboard focus with an open card or a control chosen during handoff.
- Keep the active `TerminalViewToken` across `Release` until the retiring attachment reports its outcome. Yield before reporting it so the empty strip is published first.
- Render startup, live state and disconnects from the same snapshot queue. On `Ended`, clear the terminal area, Backstage and notifications and show the adapter status without awaiting renderers.
- Retire views in parallel. Block gestures at retirement, but let the attachment finish admitted output and any exit flush. Close each native `TermControl` on the UI thread after attachment and blink callbacks finish. Window shutdown joins all retiring views and `IMultiplexer.DisposeAsync()` even after disconnect.

# Startup, windows, and WinUI chrome

- Validate client options in `LaunchOptions`. Parse remaining arguments in `DesktopApp.ParseMultiplexer` before resolving storage or notifications. Invoke its opener once per window after synchronous validation succeeds.
- Keep `--pipe` and the concrete adapter in `App.HerdrCore.cs`. Use `IMultiplexer` and opaque IDs elsewhere.
- Keep `MultiplexerFixture` independent of the backend and local hardware. Replace `App.HerdrCore.cs` and `LocalChassis.cs`, omit the adapter and `System.Management` references, and isolate restore assets from shipping builds.
- Publish launch colors on every settings resolution, including unchanged defaults and system theme transitions. Keep the catalog browsable immediately; wait for the initial colors before enabling Settings, space/tab creation or mounting views.
- Marshal Core callbacks onto `DispatcherQueue` (dropping late callbacks after settle or close), and keep sticky settings and layout warnings separate from transient status.
- Size `MainWindow` in physical pixels before `InitializeComponent()` to avoid spurious initial narrow-window sidebar collapse, then configure title bar and `AppTheme` before `Activate()`.
- Keep `SettingsWindow` modeless and unowned: preserve focus to a previously focused pane on open, never raise `MainWindow` when Settings closes, and close Settings explicitly during async `MainWindow` shutdown while flushing settings independently of the cancelled window lifetime.
- On secondary windows, unsubscribe self-capturing `Window` handlers on close and avoid `<Window>`-root `{x:Bind}` (it subscribes to `Activated`). WinUI retains closed-window handlers in the COM Global Interface Table ([microsoft/microsoft-ui-xaml#11734](https://github.com/microsoft/microsoft-ui-xaml/pull/11734)).
- Stage sidebar-driven `TermControl` `SwapChainPanel` resizes explicitly because `TermControl` resizes asynchronously without a XAML present fence.
- Keep zero control padding, ignore VT program window-resize requests, and apply live `ControlSettings` snapshots in place without detaching (redrawing the read-only Settings preview only when rendered options change).
- Use `ReflowExpander` instead of stock `Expander` (which animates visual offset inside a full-height slot), never subclass CommunityToolkit `Segmented` (exact-type `AncestorType` template binding), and attach `TitleBarFrame` whenever `ExtendsContentIntoTitleBar` is enabled (mixed-DPI `WM_NCCALCSIZE`).
- `TabView` copies `IconSource`: replace it only when the glyph or tint changes. Listen to `UISettings.ColorValuesChanged` while loaded because High Contrast can change without `ActualThemeChanged`. Leave `Foreground` unset for High Contrast and monochrome icons.
- Never leave `SystemBackdrop` null without `AppTheme`’s solid composition brush (disposing on `Window.Closed`), guard `RequestedTheme` updates against synchronous `ActualThemeChanged` re-entrancy, and wrap control-level `<StaticResource>` brush aliases inside `ThemeDictionaries` (`Default`, `Light`, `HighContrast`) so runtime theme switches re-evaluate them.

# Notifications and privacy

- Strip orphan COM toast activation arguments before parsing and prefer a clean relaunch so Windows App SDK’s raw command-line check does not consume the first live toast click.
- Create the deferred [notification center](../Porchlight.Core/AGENTS.md#agents-and-notifications) before loading settings. Report raw window activation, minimization, Backstage card coverage (not picker visibility) and the ready, non-retiring pane. Suspend watching before hiding the displayed view, never for hidden evictions.
- Install saved rules once. Bind Settings without writing or previewing on navigation; only deliberate sound changes and play buttons preview.
- Register `AppNotificationManager` only on first background toast delivery. OS operations are best effort: serialize them off the UI thread and retry group cleanup on shutdown even after individual withdrawals. Play chimes and previews asynchronously on System Sounds outside the toast queue, independently of terminal bells.
- Freeze the displayed notice on pointer activation and while either button holds pointer capture, even in an active window or during a drag outside. Finish release dispatch before replacing it. Dismiss by instance and activate by session ID; restore the window after exact navigation.
- Use only title-free system notices for Windows and recorded notifications. Scope toast groups and activations to this instance.
- Keep terminal titles, raw hyperlink targets, terminal I/O, and clipboard contents out of OS toasts, `--notification-log`, status messages, and logs.
- Require user paste for clipboard reads; drop unfocused OSC 52 writes at arrival and re-check focus, active view eligibility, and default-off permission at UI delivery.
- Re-verify gesture eligibility at UI delivery before opening hyperlinks against the terminal’s execution machine, and show that machine on the Backstage switcher whenever it differs from `Origin`.

# Guides

- For native build prerequisites or launch options, see [Build and launch](../../build-and-run.md).
- For pane, Settings, or window changes, see [Desktop smoke tests](../../tests/TESTING.md#desktop-smoke-tests).
