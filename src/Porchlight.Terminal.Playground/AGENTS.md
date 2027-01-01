# Invariants

## Specimens

- Feed Unicode as VT with grapheme clustering enabled. Let the text advance to the markers so width errors stay visible. Focus the view for solid block-cursor replay.
- Read selection text only on demand from a known specimen. Never inspect ConPTY selections, even after exit; selection presence and clearing need no text.
- Feed Kitty graphics as ordinary VT. Switch between distinct live views without replaying the upload: reusing one surface or re-sending the PNG would hide image isolation failures.

## Local shell ownership

- Keep ConPTY and clipboard policy in the [Playground host](../../docs/adr/0001-terminal-surface.md). Connect at the measured grid. Never mix specimen VT with shell output or retain user input in diagnostics.
- Keep clipboard payloads and raw link targets out of diagnostics, notices and logs. Report outcomes only, including on Windows operation failures.
- The UI and synchronous reply path must never wait on pipe I/O. Keep draining stdout through console close, even after a surface fault. Serialize resize with close.
- Only genuine EOF after natural exit completes the binding. On host stop, detach immediately and reap the entire process tree before window shutdown.

# Current decisions

## Transport and qualification

- Split the selection word at the measured margin. Keep [edge qualification](../../tests/TESTING.md#attended-selection-checks) controls beside the full-height panel; the native surface alone chooses the activation band and speed.
- Show the last pointer report only from the deterministic specimen. Use the [mouse probe](../../tests/TESTING.md#attended-mouse-reporting-checks) for child receipts and a normal ancestor wheel handler for bubbling, not zoom or mode inference.
- Share the explicit web link between the read-only OSC 8 specimen and the writable Mouse sample so [attended checks](../../tests/TESTING.md#attended-clipboard-and-hyperlink-checks) can compare local and reporting gestures without a shell. Keep unsafe paste fixed and independent of clipboard access.
- Use one bounded FIFO with separate counts for keyboard, paste, pointer, replies and focus reports. Charge in-flight records until written; replaying a partial record can duplicate commands.
- Assign the Job Object at process creation so descendants cannot escape during startup. Keep the [probe](../../tests/TESTING.md#terminal-foundation) independent of profiles, clipboard state and external shells.
