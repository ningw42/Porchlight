# Identity and order

- Use core machine IDs, never aliases. The gateway forbids `/` in machine IDs; a space key is `<machine>/<space>` (the space may contain slashes). Tab and session keys are `tab/<machine>/<local>` and `session/<machine>/<local>`. Use these tokens verbatim for automation; only this adapter may interpret them.
- Preserve directory and ledger order. Project each placed root as one pane, and copy the surviving Backstage links without reconstructing wire ancestry.

# Creation

- Check `terminal.run` support before decoding targets. Split space IDs at the first slash; ignore unrecognized source hints.
- Return confirmed space and tab keys from the pinned route.

# Tab closure

- Check `terminal.kill` support before decoding a tab token. Revalidate the placed root and route under the Core gate. Keep one kill slot independent of launches until reply or disconnect; never time out or retry.
- Report acceptance without changing placement or attachments.

# Attachments

- Decode opaque session tokens without throwing. Report non-live connections as disconnected and unknown tokens on live connections as unavailable.
- Let Core infer the slot and validate the execution and Backstage origin routes under its gate. A published snapshot can already be stale.

# Agent attention

- Reject default IDs before checking the connection. Forward `Watch` synchronously through `ForCommand().Session`; decode only `session` tokens and pass null for unrecognized tokens to clear the prior watch.
- Read the bound `CoreSession` directly in `DrainAttention`. Return an empty array before binding; unlike the live command target, the bound session retains final retractions for one drain after `Ended` or disposal.

# Publication

- Own discovery, cold-start progress, safe startup failures and one Core session per adapter. Bind launch names once against the first capture. Recheck exact placement against its origin, not every pending layout.
- Subscribe before the initial pull. Capture each directory update and watch reversal under the Core gate, even within one frame. Only the transition losing a live root on an available route can mark it disowned; exclude Backstage.
- Drain in capture order. Serialize timeline publication and the paired bridge swap under the adapter gate, including startup and shutdown. Signal outside both gates.
- Return disconnected create and close results only after signaling `Ended` on failure: join startup before binding or `GatewayEnded` afterward, never renderer teardown. While connecting, reject immediately.
- Drain live captures through `Next` before signaling `Ended` and completing the gateway. A projection failure overrides graceful detach. Join publishers and renderers on disposal, not on disconnect.

# Temporary bridge

- Keep tab, machine and space key construction private. Only watch and notification code may use the live session and session translations. Retire those and the paired read in M7; move Core internals here in M8. See the [roadmap](../../docs/roadmaps/multiplexer.md).
