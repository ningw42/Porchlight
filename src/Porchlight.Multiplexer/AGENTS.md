# Contract

- Keep this plain .NET seam independent of Core, adapters, UI frameworks and thread affinity. Grow it only as callers migrate; see [ADR-0002](../../docs/adr/0002-multiplexer.md).
- Treat machine, space, tab and session IDs as ordinal, opaque keys unique per kind across a snapshot. Preserve adapter order. A tab owns a layout; a pane is keyed by its session, not by the tab.
- Use `ProgramIdentity.Id` as an optional semantic key for matching and grouping programs across backends, not as an entity ID. Display `DisplayName` and leave program catalogs to adapters.
- Construct complete immutable revisions. Validate placement and lineage at the root: every session is in exactly one pane or Backstage, and only placed sessions can have agents. Execution and ownership may differ.

# Machine reconnect

- Retry a configured machine by opaque ID, independent of selection, creation, closure and other machines. Use `MachineSnapshot.IsReconnectEligible`, not a capability or display label.
- Acceptance confirms the request, not recovery. Only snapshots report health. Reject default IDs synchronously, return safe refusals, and signal `Ended` before settling pending requests as disconnected.

# Creation

- Keep launch colors local to one client. Capture them per creation attempt without changing the catalog; cell pixels belong to a view.
- Gate new spaces and tabs independently. Target the machine or space, respectively; a source session is only a context hint.
- Reject default IDs synchronously. Return runtime failures as safe messages. Publish and signal placement before confirming space and tab IDs, and `Ended` before reporting connection loss. Only the snapshot carries disconnect status.

# Tab closure

- Gate on close capability and target the tab, not a pane. Acceptance confirms intent only; leave selection, attachments and layout removal independent. Feedback deadlines never cancel the request.
- Reject default IDs synchronously. Return safe refusals; on connection loss or disposal publish and signal `Ended` before returning `Disconnected`.

# Attachments

- Target a terminal session, never its tab, space or placement role. Reject invalid arguments synchronously; report runtime failures through the same non-faulting handle regardless of timing.
- Deliver raw VT bytes serially off the reader. Credit on return; flush only an uninterrupted confirmed exit. Keep automatic replies separate from user input in the same ordered stream as resize, focus and display changes. Display facts never claim size leadership.
- Stop accepting commands when ending begins. Join output callbacks before completion. Only `Detached` is silent; disposing an attachment never ends its session.

# Agent attention

- Read the roster from `Agents`. Pull one-shot attention separately on `SnapshotChanged`; never infer arrivals from roster differences. Keep delivery rules and sounds in the shell. A startup cursor can track uninterrupted attention while rules load, but never replaces the outbox.
- Watch only a ready, uncovered pane by session ID, independently of terminal focus. Clear on null or an ineligible target. Cancel undrained raises or retract delivered alerts before `Watch` returns, even when roster publication lags.
- Drain each session’s latest edge once, oldest first. Treat initial and replacement snapshots, resyncs and reconnects as silent baselines. Preserve final retractions after `Ended`.
- Without agent supervision, still reject default watch IDs synchronously in every state and drain an empty array.

# Observation

- Treat `SnapshotChanged` as invalidation only. Pull the latest snapshot for repaint; use one single-consumer cursor per ordered fold. Serialize timeline publications, linking each revision before exposing it as current.
- Report disowned live sessions absent from the catalog on the losing revision only. Backstage moves remain in the catalog; route loss is not disownment.
- Advance from optional startup progress to live revisions to terminal `Ended` (maximum revision). Startup can fail directly. Only live snapshots carry a catalog; only non-live snapshots carry adapter status.
- Chain live publications with `Next` so machine replacements and drops survive coalesced reads. A pinned launch target need not be present in the catalog.
- Complete disposal only after startup, workers, callbacks and renderers have stopped.
