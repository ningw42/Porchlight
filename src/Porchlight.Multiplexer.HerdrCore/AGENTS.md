# Identity and order

- Use core machine IDs, never aliases. The gateway forbids `/` in machine IDs; a space key is `<machine>/<space>` (the space may contain slashes). Tab and session keys are `tab/<machine>/<local>` and `session/<machine>/<local>`. Use these tokens verbatim for automation; only this adapter may interpret them.
- Preserve directory and ledger order. Project each placed root as one pane, and copy the surviving Backstage links without reconstructing wire ancestry.

# Creation

- Check `terminal.run` support before decoding targets. Split space IDs at the first slash; ignore unrecognized source hints.
- Return confirmed space and tab keys from the pinned route. On disconnect join `GatewayEnded` for publication, not renderer teardown.

# Attachments

- Decode opaque session tokens without throwing. Report non-live connections as disconnected and unknown tokens on live connections as unavailable.
- Let Core infer the slot and validate the execution and Backstage origin routes under its gate. A published snapshot can already be stale.

# Publication

- Own discovery, cold-start progress, safe startup failures and one Core session per adapter. Bind launch names once against the first capture. Recheck exact placement against its origin, not every pending layout.
- Subscribe before the initial pull. Capture directory, agents and capabilities under the Core gate, including each watch reversal. Drain in capture order on workers and signal outside both gates.
- Drain live captures through `Next` before signaling `Ended` and completing the gateway. A projection failure overrides graceful detach. Join publishers and renderers on disposal, not on disconnect.

# Temporary bridge

- Keep the paired read and translations on the concrete adapter only. Read the directory and live session paired with the rendered snapshot, never a second live read.
- Return only the handoff tracker from `ExitBridge.Create`; terminal views keep the original session ID.
- Keep machine and space key construction private. Retire tab routes and `ExitBridge` in M6, and session routes and the paired read in M7. Move Core internals here and drop the Core reference in M8. See the [roadmap](../../docs/roadmaps/multiplexer.md).
