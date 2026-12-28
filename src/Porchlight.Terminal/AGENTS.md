# Terminal surface

- Keep Ghostty and its callbacks behind the C API. Only VT ingestion produces protocol replies; key and paste encoders return user input to the caller.
- Stop all callers before destroying a handle. Retire a faulted stream rather than replaying partially consumed bytes.
- Device loss retires the renderer generation and its bound targets. Other graphics failures drop target buffers for a later redraw. Neither faults the VT stream.
- Keep surfaces CPU-only. Use DirectWrite `CellGeometry` for both Ghostty resize and physical drawing. Commit layout while held, but leave the displayed frame untouched until synchronized output ends.

# Rendering

- Lock target → surface render state → surface state. Release surface state after Ghostty begin-update, before end-update or the renderer GPU lock (always last). VT ingestion takes only the surface state lock.
- Keep textures on the target. Bind it to one renderer generation; share separate automatic and strict WARP devices until the last surface and target are gone.
- Unbind the Direct2D bitmap on every draw exit. Mark a snapshot clean only after successful submission.
- Keep [headless verification](../../tests/TESTING.md#terminal-foundation) independent of the WinUI and multiplexer builds.
