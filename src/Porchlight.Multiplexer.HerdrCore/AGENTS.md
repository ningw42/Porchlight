# Identity and order

- Use core machine IDs, never aliases. The gateway forbids `/` in machine IDs; a space key is `<machine>/<space>` (the space may contain slashes). Tab and session keys are `tab/<machine>/<local>` and `session/<machine>/<local>`. Use these tokens verbatim for automation; only this adapter may interpret them.
- Preserve directory and ledger order. Project each placed root as one pane, and copy the surviving Backstage links without reconstructing wire ancestry.

# Publication

- Bind one adapter to one Core session. Subscribe before the initial pull. Capture directory, agents and capabilities under the Core gate, including each watch reversal. Drain in capture order on workers and signal outside both gates.
- Fail closed with a client-authored diagnostic on invalid projection. Only teardown publishes and signals the empty snapshot, after draining live captures and before gateway completion.

# Temporary bridge

- Keep the paired read and translations on the concrete adapter only. Use the directory paired with the rendered snapshot, never a second live read.
- Retire public selection mappings in M2, creation routes in M5, tab routes in M6, and session routes and the paired read in M7. Move Core internals here and drop the Core reference in M8. See the [roadmap](../../docs/roadmaps/multiplexer.md).
