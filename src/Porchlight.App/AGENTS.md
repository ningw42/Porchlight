# Build platforms

- Keep the app RID, NuGet assets, and native helper aligned with the selected target platform. The compiler host may differ from the target when cross-compiling.

# Sidebar layout

- Machine groups own their reveal height so adjacent cards keep their 6 DIP spacing throughout expand and collapse. At rest an expanded group follows the space list’s natural height.
- Sidebar mode is independent of terminal selection and focus. Both browser viewports reserve the same inset for an expanded scrollbar.
- Render the machine tree and roster from the same directory revision. If a reader update overtakes a repaint, let its queued catalog refresh publish both views together.

# Selection and lifetime

- Route every navigation to the exact terminal: root terminals open their space tab (dismissing Backstage) after validating machine ID and address, while Backstage terminals open in the Backstage card without switching spaces (`--select` enters the origin’s space or machine underneath first). Watch only a ready, uncovered workspace pane in the active main window; opening a picker keeps the watch, while opening the Backstage card clears it immediately.
- Mount one workspace view per Root `TerminalRef` on first selection, including startup selection. Browsing and unvisited tabs allocate none. Switch cached views in one XAML turn; hide rather than evict when the new scope is empty.
- Keep hidden Roots attached, streaming, and updated with live options. Send focus-out and exclude them from input, tab order, hit testing, watch, layout and sidebar staging. Publish their settled grid on reveal.
- Evict on stream end, lost workspace ownership, unavailable or reassigned execution route, gateway loss or window close. Evict unplaced hidden Roots immediately without changing selection, focus or status.
- If catalog removal precedes the displayed Root’s stream end, keep its view mounted for trailing output until CLOSE, kill handoff, space pruning or navigation. Only the displayed Root may hand off.
- Keep the covered workspace pane mounted, attached, unfocused, and hit-test-disabled behind the dim veil while the Backstage card is open so dismissal restores focus without reattaching. Reconcile spontaneous covered-tab exits and space handoffs silently behind the veil (`HandoffFocus.None`), and step the card’s active scope down (`Agent → Space → Machine`) in place if its root agent stops reporting, exits, or its space closes.
- Stacks and the card switcher always open the Backstage picker first, even for a single item. Exact breadcrumb and `--select` targets open directly. Close only an open picker on `Escape`; pass `Escape` and `Alt+Left` straight to the card’s terminal when the picker is closed. On `EndKind.Exited` inside the card, retain final rendered output with an exit banner and never redirect input to the covered pane.
- Backstage shares one `Auxiliary` slot across descendants. Uncover immediately on dismissal; finish retiring the old view before mounting another. Hidden and covered views still answer synchronous VT queries on their own channels.
- Remember the selected tab per machine and space for this window only. Enter a neighboring space through the same tab memory as sidebar selection, without expanding a group or changing sidebar mode.
- Release the viewer and clear the strip and add button as soon as the selected space is pruned. Keep the pending exit through our own detach acknowledgment; a real stream end still belongs to that selection until navigation supersedes it.
- A create click selects only the shell confirmed by both the launch reply and its catalog placement. An unanswered launch stays pending. After acknowledgment, wait up to 30 seconds for a live placement, then release the controls without retrying or selecting a late tab. Later navigation or disconnect revokes the selection intent.
- Closing the window detaches. Closing a tab targets that terminal, selected or not; remove the tab only when the catalog confirms it is gone.
- Reconcile against the directory that supplied the outgoing strip. Follow only after catalog removal **and** an exited stream or accepted `terminal.kill`, in either order. Remember the tab now in that slot (or the last tab), like [herdr-app](https://github.com/herdrdev/herdr-app/blob/v0.1.18/src/model.rs#L425-L441). Clear the notice on handoff; otherwise keep the stream’s end message.
- Navigation and gateway loss cancel a pending handoff. A pending creation, a move to another space, or loss of ownership while still live permits only revocation, even after an accepted kill. Otherwise, detach or stream loss cancels follow unless a kill was already accepted; refusing a retry does not undo acceptance.
- A spontaneous exit transfers keyboard focus only from a focused pane in the active main window. A tab-strip close uses selection focus. Respect focus moved elsewhere while waiting for a close, prune or attachment.
- The 10-second close deadline is for feedback only. An unanswered kill keeps its single slot, and a late acceptance still completes the close.
- Retire all connections in parallel on shutdown. Release each native control on the UI thread after its attachment and output callbacks finish.

# Rendering and privacy

- Keep terminal titles in-process. Windows notifications and diagnostic recordings carry only structured routing and display fields; register with Windows only on first background delivery.
- Map each notification kind to the same Windows sound event for foreground chimes and background toasts. Play foreground aliases asynchronously on System Sounds, outside the toast queue. Leave background audio and quiet rules to Windows. Terminal bells are independent.
- An active main window is foreground. Active Settings also counts as foreground unless the main window is minimized. Let activation handoffs settle before routing background arrivals; pane focus and clipboard authorization follow main-window activation only.
- Keep in-app notices above the Backstage veil and live over the workspace independently of pane layout and keyboard focus. Bind clicks to the displayed notice’s terminal; a queued click must not navigate to its replacement.
- The live terminal fills the workspace frame. In both the live pane and Settings preview, the first visible cell starts at the terminal control’s top-left edge.
- `TermControl` resizes its `SwapChainPanel` asynchronously without a present fence. Each `ViewerHost` owns its width hold on animated expand, right-aligned clip on collapse and staged buffer for instant collapse. `MainWindow.UpdateSidebar` coordinates both views on one animation or rendering tick; the tick is not a synchronization barrier.
- `TerminalOptionsState` publishes one UI-thread snapshot to each mounted viewer’s `TerminalOptionsSession` and to `TerminalAppearancePreview`. The preview mounts on first apply and uses `RendersSamePreviewAs` against its last successful render.
- The preview owns its native control and sample connection, shares the live scrollbar policy, and stays read-only, non-tab-stop, and hit-test-transparent.
- Give the mounted `TermControl` a fresh, getter-only `ControlSettings` via `UpdateControlSettings` for every control-settings edit. The control owns font, scrollbar, cursor shape, and palette update semantics; keep its connection attached.
- Cursor blink is renderer-local: deliver live changes at a safe VT boundary, never to the program. The preview paints the effective blink mode as part of its specimen reload.
- Keep window sizing under user control: program resize requests leave the window and terminal grid unchanged. User-driven pane resizes update the attached terminal, and size queries report the actual grid.
- At UI delivery, discard hyperlink activations from hidden, covered or retired panes before scheduling a shell open. Use the terminal’s execution machine for locality—showing that machine on the Backstage card switcher whenever it differs from the origin root’s machine—and keep raw targets out of logs, status messages, and notifications on both success and failure.
- Clipboard reads require a user paste. Drop OSC 52 writes from unfocused views before queuing. Require focus and explicit, default-off permission at delivery. Keep terminal input, output, and clipboard contents out of logs.
- Confine WinRT control types and renderer properties (`CursorStyle`, `ScrollbarState`, `IntenseIsBold`/`IntenseIsBright`, `float` font size, comma-formatted `FontFace`, widened `NativeFeatures`) to `ControlSettings` and the native adapter boundary.

# Settings and gateway lifecycle

- Use Toolkit `Segmented` directly for segmented pickers. Its built-in peer exposes selection, and its horizontal layout binds to an ancestor of that exact type; subclasses stack items vertically.
- Before the first XAML layout, center `MainWindow` at 80% of the launch display’s work-area width and height in physical pixels. Leave later bounds to the user.
- Before first activation, center `SettingsWindow` over the viewer at 920 × 560 DIPs using the viewer’s display scale. Clamp its size and position to that display’s work area. Preserve user-adjusted bounds on reactivation.
- Keep Settings modeless and unowned. When invoked from a focused pane, preserve input to that mounted pane on normal window activation; respect later focus changes and keyboard navigation. Closing Settings must not raise the main window.
- Strip orphan COM activation arguments before parsing. Prefer a clean relaunch because the Windows App SDK reads the OS command line and can consume the first new toast click; if relaunch fails, open the window in-process with the stripped arguments.
- Keep launch-argument and settings-storage validation synchronous before starting `LoadSettingsAsync` and `CoreConnector.ConnectAsync` independently.
- Marshal `CoreConnector`'s `onStarting` callback (`"Starting HerdR…"`) onto the UI thread via `DispatcherQueue.TryEnqueue`, ignoring late callbacks once the connect attempt settles or the window begins closing (never marshal `SynchronizationContext` inside `Porchlight.Core`). Clear `Status` before calling `RefreshList` so real initial selection notices are preserved.
- Display settings warnings in `SettingsStatus`, layout warnings in `LayoutStatus`, and gateway/selection notices in `Status`—keep all three strictly separate. Keep `WatchGateway` manual on mid-session disconnects without respawning a core.
- Await `SettingsStore.OpenAsync` independently of gateway connection before enabling Settings or mounting the first pane.
- On `AppWindow.Closing`, close `SettingsWindow`, cancel the window lifetime token, await any in-progress `connecting` task and startup settings load, and await `SettingsStore.FlushAsync()` alongside teardown without passing the cancelled window lifetime token; notify the user if flush fails.
- After `InitializeComponent()`, configure the title bar, attach the window to `AppTheme`, then `Activate()`. Settings extends its backdrop into a WinUI `TitleBar` with system caption buttons when customization is supported; the main window keeps its custom tab strip.
- Attach `TitleBarFrame` whenever `ExtendsContentIntoTitleBar` is enabled so maximized client tops align to the active display's work area across mixed-DPI monitors without altering restored frames or the native-caption fallback.
- `AppTheme` owns `RequestedTheme`, `AppWindowTitleBar.PreferredTheme`, and `Window.SystemBackdrop`, uses a theme- and High-Contrast-aware solid composition brush for `None` and unsupported OS fallback, and disposes/clears the active backdrop while detaching on `Window.Closed`.
- Update `RequestedTheme` under a re-entrancy guard before reading the primary root's `ActualTheme` to resolve the terminal scheme, and place control-level `<StaticResource>` brush aliases inside `<ResourceDictionary.ThemeDictionaries>` (`Default`, `Light`, `HighContrast`) so runtime theme switches re-evaluate them.

# Guides

- For native build prerequisites or launch options, see [Build and launch](../../build-and-run.md).
- For pane, Settings, or window changes, see [Desktop smoke tests](../../tests/TESTING.md#desktop-smoke-tests).
