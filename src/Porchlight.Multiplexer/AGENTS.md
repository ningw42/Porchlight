# Contract

- Keep this plain .NET seam independent of Core, adapters, UI frameworks and thread affinity. Grow it only as callers migrate; see [ADR-0002](../../docs/adr/0002-multiplexer.md).
- Treat IDs as ordinal, opaque keys unique per kind across a snapshot. Preserve adapter order. A tab owns a layout; a pane is keyed by its session, not by the tab.
- Construct complete immutable revisions. Validate placement and lineage at the root: every session is in exactly one pane or Backstage, and only placed sessions can have agents. Execution and ownership may differ.

# Creation

- Gate new spaces and tabs independently. Target the machine or space, respectively; a source session is only a context hint.
- Reject default IDs synchronously. Return runtime failures as safe messages. Publish and signal placement before confirming space and tab IDs, and `Ended` before reporting connection loss. Only the snapshot carries disconnect status.

# Tab closure

- Gate on close capability and target the tab, not a pane. Acceptance confirms intent only; leave selection, attachments and layout removal independent. Feedback deadlines never cancel the request.
- Reject default IDs synchronously. Return safe refusals; on connection loss or disposal publish and signal `Ended` before returning `Disconnected`.

# Attachments

- Target a terminal session, never its tab, space or placement role. Reject invalid arguments synchronously; report runtime failures through the same non-faulting handle regardless of timing.
- Deliver raw VT bytes serially off the reader. Credit on return; flush only an uninterrupted confirmed exit. Keep automatic replies separate from user input in the same ordered stream as resize and focus.
- Stop accepting commands when ending begins. Join output callbacks before completion. Only `Detached` is silent; disposing an attachment never ends its session.

# Observation

- Treat `SnapshotChanged` as invalidation only. Pull the latest snapshot for repaint; use one single-consumer cursor per ordered fold. Serialize timeline publications, linking each revision before exposing it as current.
- Report disowned live sessions absent from the catalog on the losing revision only. Backstage moves remain in the catalog; route loss is not disownment.
- Advance from optional startup progress to live revisions to terminal `Ended` (maximum revision). Startup can fail directly. Only live snapshots carry a catalog; only non-live snapshots carry adapter status.
- Chain live publications with `Next` so machine replacements and drops survive coalesced reads. A pinned launch target need not be present in the catalog.
- Complete disposal only after startup, workers, callbacks and renderers have stopped.
