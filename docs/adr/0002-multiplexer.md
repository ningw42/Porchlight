# Separate the GUI shell from the multiplexer backend

Porchlight’s WinUI shell uses the backend-neutral **multiplexer** contract in `Porchlight.Multiplexer` for layout, terminal sessions, and attachments. The shell no longer depends directly on `herdr-core` sessions. The shipping adapter pairs `herdr-core`’s terminal runtime with client-managed layout documents. A future adapter for a multiplexer such as [`rex`](https://www.superlogical.com/rex/docs/what-is-rex#sessions-windows-and-blocks) could expose server-managed layout through the same contract without duplicating the UI.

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
- **Container and close invariants:** A `Tab` always holds at least one `Pane` (closing or unplacing its last pane closes the tab); a `Space` may hold zero or more tabs. Switching views can keep **attachments** open. Closing a window ends its attachments, not the sessions; closing a pane or tab asks the backend to end its terminal session(s). Keeping a session running outside a pane is a separate unplace/park operation.
- **Backstage and out-of-scope constructs:** `Backstage` holds live terminal sessions not placed in any tiled pane, with optional parent/child lineage (`herdr-core`’s parentless-root and descendant rules live inside the `herdr-core` adapter; `rex` detached blocks project flat). The MVP layout covers only tiled binary splits of terminal panes: adapters omit non-terminal blocks and project non-tiled live terminal sessions (such as `rex` floating-layer terminals) into Backstage.

## Boundary Guidelines

- **One backend per window:** Startup creates one adapter per window. The shipping build uses `herdr-core`; the `MultiplexerFixture` build substitutes a test adapter. Backends are never mixed inside one window.
- **Decouple shell, backend, and terminal view:** The GUI shell depends only on the multiplexer contract and terminal view—never on `herdr-core`, `rex`, transports, wire formats, documents, or labels. Backend adapters hide how machines are reached (one local relay pipe or multiple direct/SSH/Tailscale server connections) and stay plain `.NET` without WinUI, WinRT, or UI-thread affinity. Only the GUI shell wires a multiplexer attachment to a terminal view, keeping this seam orthogonal to [ADR-0001](0001-terminal-surface.md).
- **Immutable UI-backing snapshots:** The multiplexer publishes complete, immutable snapshots covering machines, spaces, tabs, split trees, terminal sessions, Backstage, agents, capabilities, and warnings as one consistent revision. Adapters swap snapshot references atomically off the UI thread; the GUI shell keeps only its visual controls mutable and reconciles them against the latest snapshot—never applying push mutation deltas or reading separate projections that can disagree on revision.
- **Pull-based observer and unidirectional intents:** UI updates follow a pull-based observer pattern (signal + query) with command–query separation. Every state change—whether triggered by this window’s intent-based operations or external backend activity—flows through one pipeline: the adapter publishes a new immutable snapshot and signals invalidation, and the shell coalesces repaints on the UI thread and queries the latest snapshot. Intent operations return only action-specific outcomes or confirmations, never a UI snapshot for a separate inline render path, and optional actions are gated strictly on explicit capability flags—never on backend identity.
- **Edge-triggered UI events:** Prefer level-triggered snapshot state over edges. When an interaction genuinely depends on a one-shot transition, apply the lightest mechanism that fits, in order:
  1. *Monotonic revision counters or state flags* inside the immutable snapshot whenever the UI only needs to know a transition occurred across coalesced repaints.
  2. *One-shot async completions* for user commands and finite connection or attachment lifecycles.
  3. *Drainable coalesced outbox* pulled by the UI thread once ready for side effects (such as chimes, OS toasts, or announcements) that cannot be derived from snapshot diffs and must not replay on reconnect baselines.
  4. *Ordered snapshot fold* strictly inside the shell for window-local state machines that must observe every published revision in order without exposing window-local selection to the backend.
- **Window-local presentation:** Active space, selected tab, focused pane, and zoom stay strictly per window. Backends receive focus or watch signals for terminal sizing, ownership, or attention tracking without synchronizing view selection across clients.
- **Client-authored diagnostics:** Disconnect messages, layout warnings, and offline guidance are authored by the adapter; raw stderr, RPC errors, OS messages, and terminal bytes never cross into UI diagnostics, toasts, or logs.

The trade-off is maintaining a multiplexer contract while initially shipping only one adapter (`herdr-core`). Keep the seam minimal: grow operations from Porchlight’s actual UI requirements rather than speculative backend features, and refine the contract when a second adapter lands.

**Open attachment decision:** The [Rex prototype (#260)](https://github.com/ningw42/Porchlight/issues/260#issuecomment-8148089920) verified that a fresh terminal stream starts with a Ghostty snapshot followed by live VT and inline Rex metadata. The adapter owns transport framing and metadata; the [terminal surface](0001-terminal-surface.md) owns native restoration. Define how the current VT-only attachment interface conveys initialization and preserves trailing live bytes before integrating Rex. Keep backend-specific details out of WinUI. See the [migration roadmap](../roadmaps/multiplexer.md).
