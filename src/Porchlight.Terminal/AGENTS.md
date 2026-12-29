# Invariants

## Native boundary

- Keep Ghostty and its callbacks behind the [surface C API](../../docs/adr/0001-terminal-surface.md#projects). Join all calls before destroying a handle.

## Terminal state

- Keep VT processing and terminal state usable without a presentation target or GPU. Graphics failures must not retire the stream.
- Keep user input separate from automatic replies, including during paste. Never replay bytes after a partial write faults the stream.
- Size the grid and draw cells from the same geometry. During synchronized output, commit layout changes without revealing a partial frame.

## Rendering

- Presentation memory should scale with visible views, not retained panes. Mark a snapshot clean only after successful submission.
- Exercise the live renderer in [offscreen tests](../../tests/TESTING.md#terminal-foundation) without WinUI or a multiplexer.

# Current decisions

## Ghostty integration

- Ghostty ends synchronized output on resize. Preserve the hold across host layout changes until the program releases it.

## Windows renderer

- DirectWrite supplies cell metrics. Direct2D paints in physical pixels on a shared D3D11 device, into either an offscreen texture or a DXGI composition swap chain.
- Automatic and strict WARP renderers are separate. Each target owns its buffers and stays on one device generation. Device loss invalidates the whole generation; other draw failures discard only that target’s buffers.
- Lock target → render state → surface state. Release surface state between Ghostty’s begin-update and end-update so VT ingestion can continue. Take the GPU lock last.
- Unbind the Direct2D bitmap on every draw exit so the shared context releases the back buffer before resize.
