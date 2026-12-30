# Invariants

## Stream and input

- Detaching the [replacement view](../../docs/adr/0001-terminal-surface.md) stops delivery, not the session. Hidden and covered views still process VT and reply, but reject user input. Hidden views cannot claim grid size.
- Claim one source explicitly. A repaint needs a commit, a snapshot needs FINISH, and neither overrides synchronized output. Disabling terminal input still permits scrolling.
- Keep clipboard access and paste authorization in the host. A keyboard paste belongs to one uninterrupted focus lifetime; a toolbar paste requires a live visible destination, not keyboard focus.
- Send keyboard and paste bytes with their provenance, separately from a single contiguous reply per write. User input must not wait for synchronous reply delivery.
- Keep workers independent of XAML and UI progress. Host callbacks, presentation and teardown must run outside the stream lock so protocol replies can finish.

## Presentation

- Convert panel dimensions to physical pixels once. Let the native surface derive the grid. Neither a state change nor a successful write proves a frame is ready to reveal.
- Inline images follow the existing byte stream and presentation path. Keep decoding, storage and compositing native; the view needs no image API or Ghostty/WIC imports.
- Keep the control [testable without a window](../../tests/TESTING.md#terminal-foundation) and specimens in the Playground.

# Current decisions

## Binding

- Reserve the stream through synchronous reply delivery, but invoke the sink only after native calls return. Recheck after each cell → grid → focus notification: callbacks can detach or change layout.

## Keyboard

- Correlate characters by physical key on the UI thread. Probe the layout without changing the dead-key buffer. Drop the whole input generation on interruption, including worker reset or retirement.

## WinUI composition

- Reserve the scrollbar column before measurement. Open a lease only for an eligible frame. Update the bar and PresentedState from the successful draw, never a later emulator query.
- Alternate two targets within each visible lease. Presenting to an already bound chain can reach the compositor before the XAML thumb. Bind the newly drawn chain in the same pass as the scrollbar update; the target owns the borrowed pointer.
- Cancel the pending tick and detach the panel before releasing either target. Retry device loss once on a fresh lease, not a new stream.
