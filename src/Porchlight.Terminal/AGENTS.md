# Invariants

## Native boundary

- Keep Ghostty and its callbacks behind the [surface C API](../../docs/adr/0001-terminal-surface.md#projects). Join all calls before destroying a handle.

## Terminal state

- Keep VT processing and terminal state usable without a presentation target or GPU. Graphics failures must not retire the stream.
- Keep user input separate from automatic replies, including during paste. Never replay bytes after a partial write faults the stream.
- Commit appearance, geometry and grid together. A DirectWrite failure leaves the previous layout intact, or an unmeasured but usable initial grid. Retry on the next layout request.
- Change host defaults without replaying VT, resetting the parser or replacing program color and cursor overrides.
- Size the grid and draw cells from the same geometry. During synchronized output, commit layout changes without revealing a partial frame.

## IME composition

- Keep pre-edit out of the grid, replies and shared shaping cache. Accept a committed prefix and replacement together; only the prefix becomes keyboard bytes.
- Paint and measure the same single row of whole cell owners against the drawn viewport. A hidden cursor can still anchor pre-edit.

## Pointer routing

- Shift starts local selection or scroll even after `CSI >1s`. Latch ownership through the chord; report live modifiers and drag with the most recently pressed reported button still held. Silent cancellation cannot guarantee a balancing release after capture loss.
- Reporting requires a live surface at the active viewport and a writable transport. A filtered report never falls back to local input. Keep local, application (both axes) and alternate-scroll carry separate; only local scroll uses Windows wheel settings.

## Stream and restore

- Claim a source once. Reveal empty starts immediately, repaints on explicit commit and snapshots on FINISH. EOF alone never commits a repaint. Offscreen inspection may draw READY; synchronized output still blocks every draw.
- Keep inspection and layout independent of byte delivery. Only the restore worker may access Ghostty’s borrowed terminal until FINISH or abort. Free the decoder before transferring or freeing that terminal.
- At READY apply the host scrollback policy and cell pixels at the encoded grid. At FINISH reflow before applying a lower row cap requested during restore. Previously pruned history cannot be recovered.
- Publish the latest host layout and the exact live suffix starting at SOURCE_OFFSET together. Enable replies only after the adoption resize.
- Only explicit EOF signals truncation. Cancellation stops writes without faulting: preserve the last checkpoint for an incomplete restore and keep a completed screen drawable and scrollable.

## Rendering

- Ghostty owns graphemes, cell spans and physical columns. Fit fallback ink to those cells. Replay the same shaped owner under either half of a block cursor, preserving intrinsic emoji colors.
- Keep image storage bounded per screen. Only accept direct Kitty uploads; never open terminal-supplied files or shared memory. Keep image payloads out of logs.
- Presentation memory should scale with visible views, not retained panes. Mark a snapshot clean only after successful submission.
- Exercise the live renderer in [offscreen tests](../../tests/TESTING.md#terminal-foundation) without WinUI or a multiplexer.

# Current decisions

## Ghostty integration

- Return inline mouse bytes and repeat count atomically. Stage local pointer copies before clearing selection; a buffer retry must not replay the gesture. Capture and autoscroll are post-call levels even for unhandled wheels. Guard targeting by presented mapping and scroll offset, not live output revision. Pass OS metrics and time in; keep `user32` out.
- OSC 8 also requires exact agreement with the live URI. Capture targets with the render snapshot; the last successful draw only becomes evidence when the view names its committed revision. Discard on presentation teardown, not capture loss.
- Ghostty 1.1.0 normalizes OSC 52, 1337 Copy and Kitty writes to the same callback. Arm it only between an admitted raw OSC 52 prefix and its end. Order pending program writes and successful user copies under the surface lock.
- Ghostty 1.1.0 can leave stale tracking and format bits. Probe effective modes independently of the live encoder so routing never disturbs motion deduplication.
- ConPTY decodes input as UTF-8. Only legacy byte reports are limited to cells 1..95 on each axis, including fractional edges. Suppress unsafe positions and extended buttons; release at the last safe cell.
- Resolve Kitty → modifyOtherKeys 2 → allowed Win32 → legacy VT under the surface lock. Strip layout-consumed AltGr only for legacy VT and modifyOtherKeys 2. Keep Windows layout APIs outside the DLL.
- Advance the reset epoch and signal `PT_CHANGED_INPUT_RESET` on both explicit reset and RIS. Ghostty 1.1.0’s `ghostty_terminal_reset` does not invoke the RIS callback.
- Commit cursor focus and encode any live DECSET 1004 report together. Enabling the mode is not a focus edge.
- Track the original press cell separately: Ghostty 1.1.0 can retain a gesture after pruning the anchor, and an autoscroll tick can move history without producing a selection.
- Scroll offsets and limits count physical rows. Remove Ghostty’s byte cap when limiting by rows; pruning evicts complete history pages.
- Ghostty ends synchronized output on resize. Preserve the hold across host layout changes until the program releases it.

## Incremental restoration

- Adapt ordered writes to Ghostty’s blocking reader with one borrowed chunk. Acknowledge it at the next read wait or worker exit, never just because the last byte was copied.
- Publish copied viewport rows and detached render state at READY and after each record. Pin the checkpoint through inspection so decoding can continue during a draw.
- Keep the input rendezvous and worker join outside the rendering locks. Cancel bypasses writer serialization so it can wake a blocked reader.

## Windows renderer

- Measure outside the surface lock and recheck the layout generation before committing. Report primary-family substitution only, not per-glyph fallback.
- Paint selection from row ranges, not shaping runs. Use the leading column for both halves of a wide owner; preserve contextual forms, selected-ink contrast, intrinsic emoji colors and cursor priority.
- Shape immutable rows before taking the GPU lock. Share bounded font metrics and shaping caches across surfaces and device generations. Exclude terminal cell colors and GPU resources; shaped glyphs may retain the font’s own palette colors. Use `CachePolicy::Bypass` for pre-edit because cache keys retain text.
- DirectWrite supplies cell metrics. Direct2D paints in physical pixels on a shared D3D11 device, into either an offscreen texture or a DXGI composition swap chain.
- Automatic and strict WARP renderers are separate. Each target owns its buffers and stays on one device generation. Device loss invalidates the whole generation; other draw failures discard only that target’s buffers.
- Lock target → render state → surface state. Release surface state between Ghostty’s begin-update and end-update so VT ingestion can continue. Take the GPU lock last.
- Freeze placed pixels before begin-update for both live frames and restore checkpoints. Resolve placements after end-update; a checkpoint can receive pixels after READY without adding history rows.
- Share a bounded bitmap cache per renderer generation. Key it by image generation, not the program's reusable ID. Pin uploads through EndDraw so eviction cannot break a frame.
- Unbind the Direct2D bitmap on every draw exit so the shared context releases the back buffer before resize.
