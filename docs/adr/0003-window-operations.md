# Route main-window user intent through shared window operations

Each main window has one `WindowOperations` module in `Porchlight.Core`. It is the shared entry point for every user-invocable application operation in that window, whether or not the operation has a shortcut.

Closing a tab illustrates why sharing only the underlying multiplexer request is insufficient. The close button identifies a particular tab; a shortcut may mean the current tab. `CloseCurrentTab()` resolves the selection at invocation and delegates to `CloseTab(id)`. Both paths check the target and capture focus for handoff only when closing the selected tab. A stale explicit target must never fall back to closing the current tab.

## Responsibilities

Input methods express the same intent through the same operation. The diagram shows how requests reach `WindowOperations` and which capabilities it uses, not assembly dependencies.

```mermaid
flowchart TD
    Shortcuts["Keyboard shortcuts"] --> Ops
    Controls["UI interactions"] --> Ops
    Automation["UI Automation"] -->|through UI controls| Ops
    Palette["Command palette (future)"] -.-> Ops

    subgraph Core["Porchlight.Core"]
        Ops["WindowOperations"]
        Ops --> Selection["WindowSelection"]
        Ops --> Roster["AgentRoster"]
        Ops --> Notifications["NotificationCenter"]
        Ops --> UI["WindowUI"]
    end

    Selection --> Mux["Multiplexer contract (ADR-0002)"]
    Notifications --> Mux
    UI -.->|implemented by| App["Porchlight.App"]
```

- **Input adapters** validate the event source and translate gestures or control state into intent. Selecting *Agents* is an explicit choice, not a toggle. A programmatic selection update must not trigger a second operation. Keyboard routing owns chord matching, repeat suppression and consumption of matched but unavailable shortcuts.
- **`WindowOperations`** resolves targets, exposes availability where callers need it, and rechecks the same rules at invocation. It coordinates focus and Backstage policy across input methods. When navigation dismisses a Backstage card, apply the resulting transition exactly once before dismissal so the outgoing pane stays covered.
- **Existing domain modules** retain their state and rules. `WindowSelection` owns navigation memory, multiplexer capabilities, pending requests and snapshot reconciliation. `AgentRoster` and `NotificationCenter` retain grouping and notification semantics. Operations delegate to these modules rather than maintaining parallel state or bypassing the [multiplexer contract](0002-multiplexer.md).
- **`WindowUI`** defines the window capabilities that `Porchlight.App` implements without introducing a WinUI dependency into Core. Opening Settings or switching sidebar mode can be the entire purpose of an operation. Other operations use these capabilities to render a transition or restore native focus. Control objects and input-specific mechanics stay in App.

Terminal typing and terminal-native gestures remain on the [terminal input path](0001-terminal-surface.md). Layout, automatic reconciliation and Settings form edits are not main-window operations.

## Consequences

Named methods make the interface larger than a generic intent dispatcher, but keep each operation's rules together and directly callable without a second command registry. The shortcut dispatcher passes the invoking window's operations to a static catalog callback, so the catalog never captures a window. Binding an existing operation requires only a catalog entry and tests. A genuinely new WinUI capability requires explicit wiring in both the App and test adapters.
