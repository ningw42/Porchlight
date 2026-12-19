# Contract

- Keep this plain .NET seam independent of Core, adapters, UI frameworks and thread affinity. Grow it only as callers migrate; see [ADR-0002](../../docs/adr/0002-multiplexer.md).
- Treat IDs as ordinal, opaque keys unique per kind across a snapshot. Preserve adapter order. A tab owns a layout; a pane is keyed by its session, not by the tab.
- Construct complete immutable revisions. Validate placement and lineage at the root: every session is in exactly one pane or Backstage, and only placed sessions can have agents. Execution and ownership may differ.

# Observation

- Treat `SnapshotChanged` as invalidation only. Pull `CurrentSnapshot` once per repaint, including capabilities and diagnostics.
- Advance from optional startup progress to live revisions to terminal `Ended` (maximum revision). Startup can fail directly. Only live snapshots carry a catalog; only non-live snapshots carry adapter status.
- Chain live publications with `Next` so machine replacements and drops survive coalesced reads. A pinned launch target need not be present in the catalog.
- Complete disposal only after startup, workers, callbacks and renderers have stopped.
