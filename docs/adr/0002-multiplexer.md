# Separate the GUI shell from the multiplexer backend

Porchlight’s WinUI shell currently couples directly to `herdr-core` sessions, layout documents, and attachments, while alternative backends such as [`rex`](https://www.superlogical.com/rex/docs/what-is-rex#sessions-windows-and-blocks) own multiplexer layout on the server instead of storing opaque client JSON. Introduce a backend-neutral **multiplexer** contract between the GUI shell and backend adapters—implemented today by a `herdr-core` adapter that pairs `herdr-core`’s terminal runtime with client-managed layout, and extensible to server-managed multiplexers such as `rex` without duplicating the UI stack.

## Responsibilities

Boxes and arrows show target dependency direction, not concrete projects or type names.

```mermaid
flowchart LR
    Shell["GUI shell (Porchlight.App)"] -->|uses| Mux["Multiplexer contract (model, operations, attachment, capabilities)"]
    Shell -->|hosts| View["Terminal view (TermControl or ADR-0001)"]
    HerdrCore["herdr-core backend"] -->|implements| Mux
    Rex["rex backend (future)"] -->|implements| Mux
```

| Layer | Owns |
| --- | --- |
| GUI shell | Window-local presentation state (active space, selected tab, focused pane, zoom, warm view cache), wiring attachments to terminal views, local settings, and OS notifications. |
| Multiplexer contract | Backend-neutral [domain model](../../GLOSSARY.md#language), immutable snapshots with change notifications, intent-based operations, attachment handles, and explicit capability flags. |
| Backend adapter | Discovery and startup, single- or multi-server connection topology, wire protocol, event reconciliation, layout persistence or server synchronization, agent attention projection, client-authored diagnostics, and terminal stream bridging. |

## Multiplexer Model

- **Hierarchy and identity:** `Machine` → `Space` → `Tab` → binary `Split` tree of `Pane` leaves → `Terminal session`. All IDs (`Machine`, `Space`, `Tab`, `Terminal session`) are opaque backend-assigned tokens; the GUI never parses ID syntax or derives order from IDs. A `Pane` has no separate ID in the MVP contract—it is keyed by its placed `Terminal session` (0 or 1 placement per session; 0 = Backstage).
- **Owning vs. execution machine:** Each `Space` belongs to one owning `Machine`. Each `Terminal session` has an execution `Machine` that may differ from its Space’s owning Machine.
- **Container and close invariants:** A `Tab` always holds at least one `Pane` (closing or unplacing its last pane closes the tab); a `Space` may hold zero or more tabs. Closing a window or switching views ends only **attachments**; closing a pane or tab asks the backend to end its terminal session(s). Keeping a session running outside a pane is a separate unplace/park operation.
- **Backstage and out-of-scope constructs:** `Backstage` holds live terminal sessions not placed in any tiled pane, with optional parent/child lineage (`herdr-core`’s parentless-root and descendant rules live inside the `herdr-core` adapter; `rex` detached blocks project flat). The MVP layout covers only tiled binary splits of terminal panes: adapters omit non-terminal blocks and project non-tiled live terminal sessions (such as `rex` floating-layer terminals) into Backstage.

## Boundary Guidelines

- **One backend per window:** A composition root selects a single backend adapter at startup (from settings or a launch override). Backends are never mixed inside one window.
- **Decouple shell, backend, and terminal view:** The GUI shell depends only on the multiplexer contract and terminal view—never on `herdr-core`, `rex`, transports, wire formats, documents, or labels. Backend adapters hide how machines are reached (one local relay pipe or multiple direct/SSH/Tailscale server connections) and stay plain `.NET` without WinUI, WinRT, or UI-thread affinity. Only the GUI shell wires a multiplexer attachment to a terminal view, keeping this seam orthogonal to [ADR-0001](0001-terminal-surface.md).
- **Snapshots, intents, and capabilities:** The GUI renders from a single consistent multiplexer snapshot, mutates state only through intent-based operations, and gates optional actions via explicit capability flags—never by branching on backend identity.
- **Window-local presentation:** Active space, selected tab, focused pane, and zoom stay strictly per window. Backends receive focus or watch signals for terminal sizing, ownership, or attention tracking without synchronizing view selection across clients.
- **Client-authored diagnostics:** Disconnect messages, layout warnings, and offline guidance are authored by the adapter; raw stderr, RPC errors, OS messages, and terminal bytes never cross into UI diagnostics, toasts, or logs.

The trade-off is maintaining a multiplexer contract while initially shipping only one adapter (`herdr-core`). Keep the seam minimal: grow operations from Porchlight’s actual UI requirements rather than speculative backend features, and refine the contract when a second adapter lands. **Open risk:** [ADR-0001](0001-terminal-surface.md) assumes a VT byte stream (`herdr-core` repaint plus live VT bytes), whereas `rex`’s [`rex.data.terminal.v1`](https://www.superlogical.com/rex/docs/reference/api#dataconnect) WebSocket wire format is unverified against a live server; if it carries structured screen updates instead of raw VT bytes, the attachment seam or `rex` adapter will need to bridge that before `rex` rendering ships. Concrete types and project splits belong to per-milestone specs (see the [migration roadmap](../roadmaps/multiplexer.md)) rather than this ADR.
