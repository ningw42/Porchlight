# Route main-window user intent through shared window operations

Give each main window one `WindowOperations` module in `Porchlight.Core`. Every user-invocable application operation in that window has one named implementation, whether or not it has a shortcut. Mouse, keyboard, UI Automation and future menu or command palette callers translate input into calls to the same interface.

Closing a tab illustrates why sharing only the underlying multiplexer request is insufficient. The close button identifies a particular tab; a shortcut may mean the current tab. `CloseCurrentTab()` resolves the selection at invocation and delegates to `CloseTab(id)`. Both paths check the target and capture focus for handoff only when closing the selected tab. A stale explicit target must never fall back to closing the current tab.

## Responsibilities

- **Input adapters** validate the event source and translate gestures or control state into intent. Selecting *Agents* is an explicit choice, not a toggle. A programmatic selection update must not trigger a second operation. Keyboard routing owns chord matching, repeat suppression and consumption of matched but unavailable shortcuts.
- **`WindowOperations`** resolves targets, exposes availability where callers need it, and rechecks the same rules at invocation. It coordinates focus and Backstage policy across input methods. When navigation dismisses a Backstage card, apply the resulting transition exactly once before dismissal so the outgoing pane stays covered.
- **Existing domain modules** retain their state and rules. `WindowSelection` owns navigation memory, multiplexer capabilities, pending requests and snapshot reconciliation. `AgentRoster` and `NotificationCenter` retain grouping and notification semantics. Operations delegate to these modules rather than maintaining parallel state or bypassing the [multiplexer contract](0002-multiplexer.md).
- **The App adapter** supplies required, typed window capabilities for rendering, native focus and other WinUI effects. Keep control objects and input-specific mechanics in App. Terminal typing and terminal-native gestures remain on the [terminal input path](0001-terminal-surface.md). Layout, automatic reconciliation and Settings form edits are not main-window operations.

## Consequences

Named methods make the interface larger than a generic intent dispatcher, but keep each operation's rules together and directly callable without a second command registry. The shortcut dispatcher passes the invoking window's operations to a static catalog callback, so the catalog never captures a window. Binding an existing operation requires only a catalog entry and tests. A genuinely new WinUI capability requires explicit wiring in both the App and test adapters.
