# Invariants

## Model

- Keep the [multiplexer contract](../../docs/adr/0002-multiplexer.md) independent of the shell, adapters and thread affinity. Add operations for real callers, not backend features.
- Preserve adapter order. IDs are opaque ordinal keys, unique per kind across a snapshot. A pane follows its session, not its tab. A program ID groups programs; it never identifies a session.
- Validate the complete revision: each session occupies one pane or belongs to Backstage, never both. Only placed sessions can have agents. Execution machine and owning machine can differ.

## Commands

- Reject invalid arguments synchronously. Report runtime refusals with client-authored diagnostics. Signal `Ended` before settling pending mutations as disconnected.
- Gate space creation, tab creation and tab closure independently. A source session hints at context, never the destination. Signal the confirmed placement before returning creation success.
- Keep launch colors client-local without changing the catalog. Physical cell measurements belong to individual views.
- Close targets a tab; reconnect targets a configured machine. Acceptance proves neither removal nor recovery. Only snapshots change layout and health.

## Attachments

- Attach by session regardless of placement. Disposing the attachment never ends the session. Report runtime failures through the same non-faulting handle even before a grant.
- Deliver ordered VT off the reader. Credit bytes on callback return, not presentation. Flush only an uninterrupted, confirmed exit. Stop admitting commands when ending starts and join callbacks before completion.
- Keep user input and automatic replies distinct but ordered with resize, focus and display updates, even before grant. A reply can arrive inside an output callback. Display facts never claim size leadership.

## Observation and attention

- `SnapshotChanged` signals invalidation, not a delta. Serialize revisions and link each one before exposing it as current. Startup may fail directly; `Ended` is final and carries no catalog.
- Report disownment only on the revision that loses a still-live session. Neither route loss nor a move to Backstage qualifies. A pinned launch target can be absent.
- Watch the ready, uncovered pane independently of focus. Suppress its attention synchronously, even if the roster lags. Repeating a watch is inert.
- Never infer attention from roster changes. Baselines and reconnects are silent; final retractions survive `Ended`.
- Distinguish disconnection from disposal: only disposal waits for all startup work, workers and output callbacks.

# Current decisions

## Reading revisions

- Pull `CurrentSnapshot` for repaint. For ordered state changes, publish via `Next` and give each consumer its own `SnapshotCursor` so coalescing cannot hide drops or replacements.
- Use [`DrainAttention`](IMultiplexer.cs) for one-shot delivery. An ordered cursor can establish continuity during startup, but cannot replace the outbox.
