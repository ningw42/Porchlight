# Invariants

## Stream and input

- Detaching the [replacement view](../../docs/adr/0001-terminal-surface.md) stops delivery, not the session. Hidden and covered views still process VT and reply, but reject user input. Hidden views cannot claim grid size.
- Claim one source explicitly. A repaint needs a commit, a snapshot needs FINISH, and neither overrides synchronized output. Disabling terminal input still permits scrolling.
- Keep clipboard access and paste authorization in the host. Keyboard and secondary-click reads require uninterrupted focus and registration. A toolbar paste or one-use approval needs the original live, visible destination, not terminal focus. Moving to the approval button is safe; deactivation or a terminal reset revokes consent.
- Queue only a wakeup for program writes. Take the latest value on the UI thread after any reentrant pointer copy finishes, then invoke the current handler synchronously. Revoking opt-in, registration or effective focus drops even partial writes.
- Preserve keyboard, paste and pointer provenance separately from a single contiguous reply per write. Deliver each mouse or alternate-scroll burst as one contiguous `Pointer` send outside locks. Neither input nor focus waits for reply delivery.
- Use one effective focus for typing, cursor rendering and input lifetime. Deliver the edge and optional DECSET 1004 bytes together on the UI thread, even when typing has just become ineligible. Focus never scrolls.
- Probe full layout text without mutating Windows dead-key state. Derive AltGr and consumed modifiers from raw probes; leave protocol decisions to the native surface, not mode snapshots.
- Keep workers independent of XAML and UI progress. Host callbacks, presentation and teardown must run outside the stream lock so protocol replies can finish.

## IME composition

- Retire only the finalized UTF-16 prefix after native acceptance. Its delivery survives focus loss, but belongs only to the original live sink and reset epoch. Revoke the client before terminating the suffix.
- Drain accepted changes outside edit sessions and locks. A refused synchronous edit may reorder a passed key, never a paste. Keep pre-edit text and keystrokes out of diagnostics.
- Measure only the matching presented viewport and document revision. Pending layout differs from a known clipped or invisible range.

## Pointer lifetime

- Scroll and select on visible, uncovered read-only and committed ended screens regardless of keyboard focus. Cancel capture and timers on hide, cover, unload, reset, fault or disposal without clearing a valid selection.
- Detach ownership before final delivery. Always release capture afterward, even on failure: synchronous capture loss must not cancel a new press. Reconcile worker-side anchor loss without waiting for motion.

## Presentation

- Convert panel dimensions to physical pixels once. Let the native surface derive the grid. Neither a state change nor a successful write proves a frame is ready to reveal.
- Keep shaping, font fallback and color glyphs native. Use the committed cell geometry, not XAML text measurements or managed DirectWrite bindings.
- Inline images follow the existing byte stream and presentation path. Keep decoding, storage and compositing native; the view needs no image API or Ghostty/WIC imports.
- Keep the control [testable without a window](../../tests/TESTING.md#terminal-foundation) and specimens in the Playground.

# Current decisions

## Binding

- Reserve the stream through synchronous reply delivery, but invoke the sink only after native calls return. Report focus loss immediately. On gain, recheck after each cell → grid → focus notification: callbacks can detach or change layout.

## Keyboard

- Correlate characters by physical key on the UI thread. Preserve release eligibility across deferred repeats; drop the whole generation on interruption, including worker reset or retirement.
- Bind activation to the loaded view’s XAML root and input island, not the host window. A missing listener or invisible host counts as inactive.
- Bind TSF to the focused WinUI child: the owning HWND can accept focus yet bypass composition. Use the owner for the screen origin and observe window moves separately from panel layout. See [IME checks](../../tests/TESTING.md#ime-checks) for dispatch and placement qualification.

## Pointer coordination

- `IPointerPlatform` supplies Windows metrics, time, timer leases and the drawing-area cursor. Keep the WinUI pointer in a press-scoped capture lease. A separate pointer generation rejects stale ticks independently of typing and presentation.
- Forward fractional pixels and all five buttons to the surface. Moves can change the chord; wheel events never do. Let unhandled Ctrl+wheel bubble without dropping capture.
- Probe explicit links before focus. Only a miss reaches ordinary press routing. Refresh stationary hover against committed frames and modifier changes without sending mouse motion.
- Recheck the presented mapping and scroll offset after focus. Reserve the press before callbacks; stage bytes until capture and native sync agree. Only nonempty reports require the same writable pointer transport lifetime, independent of keyboard focus.

## WinUI composition

- Reserve the scrollbar column before measurement. Open a lease only for an eligible frame. Publish the scrollbar, `PresentedState` and `PresentedTextBasis` together from the drawn frame only after binding succeeds, never from a later emulator query.
- Alternate two targets within each visible lease. Presenting to an already bound chain can reach the compositor before the XAML thumb. Bind the newly drawn chain in the same pass as the scrollbar update; the target owns the borrowed pointer.
- Cancel the pending tick and detach the panel before releasing either target. Retry device loss once on a fresh lease, not a new stream.
