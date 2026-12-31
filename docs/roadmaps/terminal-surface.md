# Terminal Surface Migration

Replace Windows Terminal’s `TermControl` in [Porchlight](../../README.md#architecture) with the `libghostty-vt`-based [terminal surface and WinUI view](../../GLOSSARY.md#language) defined in [ADR-0001](../adr/0001-terminal-surface.md), giving programs running in `herdr-core` matching keyboard, protocol, and inline-image behavior.

## Strategy

- **Build all three projects together:** Use `Porchlight.Terminal.Playground` as the development entry point from milestone 1. Grow the [native surface and managed control](../adr/0001-terminal-surface.md#projects) alongside it. Keep the Playground runnable after every milestone and retain it for regression testing after cutover.
- **Keep the Playground independent:** Use deterministic VT streams, synthetic Ghostty snapshots and a Playground-owned Windows ConPTY session. Require no direct or transitive dependency on `Porchlight.App`, `Porchlight.Core`, `Porchlight.Multiplexer*`, `herdr-core` or Rex.
- **Leave the daily app alone until cutover:** Keep `Porchlight.App` untouched and on `TermControl` through milestone 7. Switch terminal views and the Settings preview together in milestone 8, then delete the old backend without shipping the Playground, a backend toggle or a fallback path.
- **Defer implementation choices:** Decide the native build system, interop signatures, rendering internals and detailed tests in milestone specs.

## Milestones

Check a box only after the Playground builds, runs and passes that milestone’s checks. Keep headless and offscreen tests runnable without WinUI.

- [x] **1. Runnable Playground and headless foundation** — From a clean checkout, one Playground build compiles all three projects and deploys the matching native DLLs for the selected target (ARM64 or x64). Mount the control, feed a VT specimen and report the native grid size and cursor position. Text rendering starts in milestone 2. Verify creation and teardown, split UTF-8/VT input, mode-aware keys and separate user input and protocol replies headlessly. [Qualification](../../tests/TESTING.md#terminal-foundation) passed on ARM64 and x64.
- [x] **2. First visible rendering** — Render the same specimen offscreen and in the Playground. Verify cell backgrounds, styled text, cursor placement and resize updates using shared cell geometry. [Qualification](../../tests/TESTING.md#terminal-foundation) passed on ARM64 and x64.
- [x] **3. Read-only view and snapshot restoration** — Verify font and palette changes, DPI scaling and reflow at different grid sizes. Restore a native Ghostty snapshot incrementally: check the active screen at `READY`, older history through `FINISH` and ordered live VT starting in the same buffer. Coordinate the first frame with the scrollbar. [Qualification](../../tests/TESTING.md#terminal-foundation) passed on ARM64 and x64, including continuous Windows Graphics Capture.
- [x] **4. Interactive local shell** — Connect the Playground view to ConPTY. Verify typing, paste vs. automatic replies, resize, full-screen TUI transitions, return to the original primary screen and clean pane teardown. [Playground qualification](https://github.com/ningw42/Porchlight/issues/275) passed on native ARM64 and x64. [#281](https://github.com/ningw42/Porchlight/issues/281) tracks four pre-existing ARM64 shipping-app smoke failures.
- [ ] **5. Everyday terminal fidelity**
  - [x] **5.1 Unicode text rendering** (requires M2, M3) — Shape CJK, emoji and other grapheme clusters with font fallback while preserving Ghostty’s cell widths and positions. [Qualification](../../tests/TESTING.md#terminal-foundation) passed on native ARM64 and x64.
  - [x] **5.2 Keyboard and focus** (requires M4) — Handle Windows and Kitty keyboard modes, modifiers, key repeats and releases, and application-requested focus reports. [Qualification](../../tests/TESTING.md#terminal-foundation) passed on native ARM64 and x64.
  - [ ] **5.3 Scrollback and selection** (requires M5.1) — Wheel scrolling, cell hit testing, wrapped and rectangular selection, and drag autoscroll are implemented. [#307](https://github.com/ningw42/Porchlight/issues/307) tracks the remaining qualification; neither outstanding check blocks review or merge.
    - [x] Native ARM64 build, [headless suites and Playground regression](../../tests/TESTING.md#terminal-foundation).
    - [x] [Single-display run at `04f2efc`](https://github.com/ningw42/Porchlight/pull/311) on ARM64 at 150%: mouse wheel, precision touchpad, windowed acceleration and both fullscreen edges (0 and 14 px below the grid). Autoscroll stopped on re-entry, release and at scroll limits. Retain the existing native settings.
    - [ ] Live mixed-DPI checks across differently scaled displays.
    - [ ] Native x64 qualification on x64 hardware.
  - [ ] **5.4 Mouse reporting** (requires M5.3) — Report clicks, motion and wheel events in application mouse modes, including SGR encoding. Allow modifier overrides for local selection and scrolling.
  - [ ] **5.5 Clipboard and hyperlinks** (requires M5.3) — Copy selected text, paste, and route OSC 52 clipboard writes and OSC 8 link activation through host authorization.
  - [ ] **5.6 IME composition** (requires M5.1, M5.2) — Render pre-edit text, position the candidate window at the caret, and handle commit and cancellation without duplicate input.
  - [ ] **5.7 Accessibility** (requires M5.1, M5.3) — Expose text ranges, bounds, selection and caret through UI Automation. Verify screen-reader navigation.
  - [ ] **5.8 Interactive protocol fidelity** (requires M4, M5.1, M5.2, M6) — Verify capability advertisement, replies to terminal and cell size queries, and live Kitty PNGs from Pi in the Playground’s ConPTY shell. Passthrough investigation can start after M4.
- [x] **6. Inline Kitty graphics** — Decode and composite Kitty PNG placements with bounded per-surface storage, satisfying the live image behaviors in [#71](https://github.com/ningw42/Porchlight/issues/71) natively rather than translating to SIXEL. [Qualification](../../tests/TESTING.md#terminal-foundation) passed on native ARM64 and x64.
- [ ] **7. Standalone qualification** — Qualify ARM64 and x64 release builds of the Playground across mixed-DPI displays, GPU device recovery, sustained output, view teardown and the cold presentation checks below. Compare latency and memory against `TermControl` on equivalent VT fixtures.
- [ ] **8. Porchlight cutover and `TermControl` retirement** — In an isolated build, have `Porchlight.App` wire `Porchlight.Multiplexer` attachments to the qualified view and host a read-only instance for the Settings preview. Supply measured cell/color display facts, pass the [desktop and real-core suites](../../tests/TESTING.md), remove `XamlToolkit.WinUI.Terminal` and its shims, and update docs and notices.

## Guardrails and Open Questions

- **Cold presentation ([#260](https://github.com/ningw42/Porchlight/issues/260#issuecomment-8148089920)):** Capture the first visible frame including the scrollbar with delayed snapshot delivery, 2,100 numbered history lines and a held synchronized update on the alternate screen. Reject flashes of blank content, primary history or a stale scrollbar. Verify ordered live output exactly once and preserved history on alternate-screen exit.
- **VT repaint boundary ([#180](https://github.com/ningw42/Porchlight/issues/180)):** The renderer controls presentation, but `herdr-core` still needs to identify the end of its initial repaint. Never infer it from an idle timeout.
- **Porchlight parity at cutover:** Preserve detach-on-close vs. kill-on-tab-close semantics, agent-jump safety, appearance options, Windows Terminal theme/font import, and [clipboard and hyperlink safety rules](../../build-and-run.md#clipboard-and-hyperlinks).
- **Tab-switch presentation (implemented for [#30](https://github.com/ningw42/Porchlight/issues/30)):** Retain the attachment and local terminal state for each visited pane. Switch views without another attach or replay. Backstage gets one transient instance, replaced on switch and released on dismissal.
- **GPU lifetime:** Today each visited pane (`V` in total) has its own `TermControl` renderer, as does the optional Backstage card (`B = 0 or 1`). Preserve that per-pane state with `libghostty-vt`, but share one Windows renderer across views and allocate presentation buffers only for visible views. Dedicated GPU memory should scale as `O(1 + B)` rather than `O(V + B)`.
- **SIXEL support:** `TermControl` renders native SIXEL today; decide before cutover whether to support SIXEL alongside Kitty graphics or drop it explicitly.
- **Image replay on reattach ([#72](https://github.com/ningw42/Porchlight/issues/72)):** Keep live image placements when switching between warm pane views. Restoring images on a cold attach, including a reopened Backstage terminal, still depends on `herdr-core` replaying them.
