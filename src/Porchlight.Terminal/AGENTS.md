# Invariants

## Native boundary

- Keep Ghostty and its callbacks behind the [surface C API](../../docs/adr/0001-terminal-surface.md#projects). Join all calls before destroying a handle.

## Terminal state

- Keep VT processing and terminal state usable without a presentation target or GPU. Graphics failures must not retire the stream.
- Keep user input separate from automatic replies, including during paste. Never replay bytes after a partial write faults the stream.
- Commit appearance, geometry and grid together. A DirectWrite failure leaves the previous layout intact, or an unmeasured but usable initial grid. Retry on the next layout request.
- Change host defaults without replaying VT, resetting the parser or replacing program color and cursor overrides.
- Size the grid and draw cells from the same geometry. During synchronized output, commit layout changes without revealing a partial frame.

## Rendering

- Presentation memory should scale with visible views, not retained panes. Mark a snapshot clean only after successful submission.
- Exercise the live renderer in [offscreen tests](../../tests/TESTING.md#terminal-foundation) without WinUI or a multiplexer.

# Current decisions

## Ghostty integration

- Scroll offsets and limits count physical rows. Remove Ghostty’s byte cap when limiting by rows; pruning evicts complete history pages.
- Ghostty ends synchronized output on resize. Preserve the hold across host layout changes until the program releases it.

## Windows renderer

- Measure outside the surface lock and recheck the layout generation before committing. Share a bounded cache of metrics and formats by resolved font, scale and explicit height; report fallback per request.
- DirectWrite supplies cell metrics. Direct2D paints in physical pixels on a shared D3D11 device, into either an offscreen texture or a DXGI composition swap chain.
- Automatic and strict WARP renderers are separate. Each target owns its buffers and stays on one device generation. Device loss invalidates the whole generation; other draw failures discard only that target’s buffers.
- Lock target → render state → surface state. Release surface state between Ghostty’s begin-update and end-update so VT ingestion can continue. Take the GPU lock last.
- Unbind the Direct2D bitmap on every draw exit so the shared context releases the back buffer before resize.
