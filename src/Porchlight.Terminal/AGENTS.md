# Terminal surface

- Keep Ghostty and its callbacks behind the C API. Only VT ingestion produces protocol replies; key and paste encoders return user input to the caller.
- Stop all callers before destroying a handle. Retire a faulted stream rather than replaying partially consumed bytes.
- Keep terminal state and VT processing independent of presentation targets and GPU availability.
- During synchronized output, commit layout changes without updating the displayed frame.

# Rendering invariants

- Size the Ghostty grid and draw cells from the same geometry.
- Share rendering resources across views so presentation memory scales with visible views, not retained panes.
- Mark a snapshot clean only after successful submission. Graphics failures must not fault the VT stream.
- Exercise the live renderer in [offscreen tests](../../tests/TESTING.md#terminal-foundation) without WinUI or a multiplexer.

# Current Windows renderer

- DirectWrite supplies cell metrics. Direct2D draws on a shared D3D11 device into an offscreen texture or a DXGI composition swap chain.
- Automatic and strict WARP renderers have separate device lifetimes. Each target owns its buffers and belongs to one renderer generation. Device loss retires the generation and its targets; other graphics failures drop only the affected target’s buffers.
- Lock target → surface render state → surface state. Release surface state after Ghostty begin-update, before end-update or the renderer GPU lock (always last). VT ingestion takes only the surface state lock.
- Unbind the Direct2D bitmap on every draw exit so the shared context never retains a target’s back buffer.
