# Invariants

## Stream and input

- Detaching the [replacement view](../../docs/adr/0001-terminal-surface.md) stops delivery, not the session. Hidden and covered views still process VT and reply, but reject user input. Hidden views cannot claim grid size.
- Keep workers independent of XAML and UI progress. Host callbacks, presentation and teardown must run outside the stream lock so protocol replies can finish.

## Presentation

- Convert panel dimensions to physical pixels once. Let the native surface derive the grid. Neither a state change nor a successful write proves a frame is ready to reveal.
- Keep the control [testable without a window](../../tests/TESTING.md#terminal-foundation) and specimens in the Playground.

# Current decisions

## Binding

- Reserve the stream through synchronous reply delivery, but invoke the sink only after native calls return. Recheck after each cell → grid → focus notification: callbacks can detach or change layout.

## WinUI composition

- A loaded, visible, nonempty panel gets one UI-thread lease. Bind the borrowed DXGI swap chain to `SwapChainPanel` only after the first successful `Present`.
- Cancel the pending tick and detach the panel before releasing the target. Retry device loss once on a fresh lease, not a new stream.
