# Identity and order

- Use core machine IDs, never aliases. The gateway forbids `/` in machine IDs; a space key is `<machine>/<space>` (the space may contain slashes). Tab and session keys are `tab/<machine>/<local>` and `session/<machine>/<local>`. Use these tokens verbatim for automation; only this adapter may interpret them.
- Preserve directory and ledger order. Project each placed root as one pane, and copy the surviving Backstage links without reconstructing wire ancestry.

# Publication

- Own discovery, cold-start progress, safe startup failures and one Core session per adapter. Bind launch names once against the first capture. Recheck exact placement against its origin, not every pending layout.
- Subscribe before the initial pull. Capture directory, agents and capabilities under the Core gate, including each watch reversal. Drain in capture order on workers and signal outside both gates.
- Drain live captures through `Next` before signaling `Ended` and completing the gateway. A projection failure overrides graceful detach. Join publishers and renderers on disposal, not on disconnect.

# Temporary bridge

- Keep the paired read and translations on the concrete adapter only. Read the directory and live session paired with the rendered snapshot, never a second live read.
- Keep machine and space key construction private. Retire creation routes in M5, tab routes and `ExitBridge` in M6, and session routes and the paired read in M7. Move Core internals here and drop the Core reference in M8. See the [roadmap](../../docs/roadmaps/multiplexer.md).
