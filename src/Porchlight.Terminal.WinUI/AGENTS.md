# Terminal view

- Keep workers on the binding and controller, never a XAML object. Reserve the stream through reply delivery, but call the sink outside native calls and the controller gate.
- A view accepts one byte source. Detachment stops delivery without ending a session. Hidden and covered views still parse VT and send protocol replies.
- Sample the panel in DIPs and apply its composition scales once. Native cell geometry owns the grid; report cell, grid and focus changes outside the stream gate, in that order.
- Keep presentation on the UI thread. A loaded, visible, nonempty view owns one lease; cancel its tick and detach the panel before releasing the target. Never hold the stream gate over presentation or teardown.
- Avoid exposing an empty buffer: bind the borrowed DXGI swap chain to `SwapChainPanel` only after the first successful `Present`.
- State changes can arrive without frames during synchronized output. Retry device loss once on a fresh lease; presentation failures never retire the stream.
- Keep specimens and diagnostics in the Playground. The [managed tests](../../tests/TESTING.md#terminal-foundation) run the controller without a XAML window.
