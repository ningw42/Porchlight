# Terminal Surface Migration

Replace Windows Terminal’s `TermControl` in [Porchlight](../../README.md#architecture) with the `libghostty-vt`-based [terminal surface and WinUI view](../../GLOSSARY.md#language) defined in [ADR-0001](../adr/0001-terminal-surface.md), giving programs running in `herdr-core` matching keyboard, protocol, and inline-image behavior.

## Strategy

- **Build in a standalone tool host:** Develop and qualify the new surface and WinUI view inside a separate in-repo WinUI 3 tool app with no direct or transitive dependency on `Porchlight.App`, `Porchlight.Core`, `Porchlight.Multiplexer*`, or `herdr-core`.
- **Drive with fixtures and ConPTY:** Feed deterministic VT streams to the view for repeatable rendering and protocol checks, and use a tool-owned Windows ConPTY session for interactive shell and TUI work.
- **Leave the daily app alone until cutover:** Keep `Porchlight.App` on `TermControl` through milestone 7. Switch terminal views and the Settings preview together in milestone 8, then delete the old backend without shipping the tool app, a backend toggle, or a fallback path.
- **Defer concrete design to milestone specs:** Project names, native/managed APIs, rendering internals, and detailed acceptance tests belong in per-milestone specifications and GitHub issues.

## Milestones

**Keep `Porchlight.App` untouched through milestone 7.** Check a box only after that milestone’s libraries or standalone tool host build cleanly and pass their verification checks (with `Porchlight.App` still on `TermControl` for milestones 1–7, and after passing the [desktop and real-core suites](../../tests/TESTING.md) for milestone 8).

- [ ] **1. Headless surface foundation** — Package `libghostty-vt` for ARM64 and x64 behind a UI-agnostic surface boundary. Prove streaming UTF-8/VT input, clean instance lifetime, mode-aware key encoding, and separate user-input vs. protocol-reply outputs without a window.
- [ ] **2. Offscreen rendering** — Pair the surface with an initial Windows renderer. Verify offscreen cell backgrounds, styled text, cursor placement, and resize updates using shared cell geometry.
- [ ] **3. Read-only view in the tool host** — Stand up the standalone WinUI 3 tool app hosting a read-only terminal view over static VT specimens. Verify font and palette updates, DPI scaling, layout resizing, and isolation from the app, core, and multiplexer projects.
- [ ] **4. Interactive local shell in the tool host** — Connect a live terminal view in the tool app to Windows ConPTY. Verify typing, paste vs. automatic replies, resize, full-screen TUI transitions, and clean pane teardown.
- [ ] **5. Everyday terminal fidelity** — Support CJK, emoji, and font fallback on the cell grid; scrollback and selection gestures; mouse reporting; Windows and Kitty keyboard modes; IME composition; clipboard and hyperlink hooks; and UI Automation.
- [ ] **6. Inline Kitty graphics** — Decode and composite Kitty PNG placements with bounded per-surface storage, satisfying the live image behaviors in [#71](https://github.com/ningw42/Porchlight/issues/71) natively rather than translating to SIXEL.
- [ ] **7. Standalone qualification** — Qualify ARM64 and x64 release builds of the tool host across mixed-DPI displays, GPU device recovery, sustained output, view teardown, and latency/memory comparisons against `TermControl` on equivalent VT fixtures.
- [ ] **8. Porchlight cutover and `TermControl` retirement** — In an isolated build, have `Porchlight.App` wire `Porchlight.Multiplexer` attachments to the qualified view and host a read-only instance for the Settings preview. Supply measured cell/color display facts, pass the [desktop and real-core suites](../../tests/TESTING.md), remove `XamlToolkit.WinUI.Terminal` and its shims, and update docs and notices.

## Guardrails and Open Questions

- **Porchlight parity at cutover:** Preserve detach-on-close vs. kill-on-tab-close semantics, agent-jump safety, appearance options, Windows Terminal theme/font import, and [clipboard and hyperlink safety rules](../../build-and-run.md#clipboard-and-hyperlinks).
- **Tab-switch presentation (implemented for [#30](https://github.com/ningw42/Porchlight/issues/30)):** Retain the attachment and local terminal state for each visited pane. Switch views without another attach or replay. Backstage gets one transient instance, replaced on switch and released on dismissal.
- **GPU lifetime:** Today each visited pane (`V` in total) has its own `TermControl` renderer, as does the optional Backstage card (`B = 0 or 1`). Preserve that per-pane state with `libghostty-vt`, but share one Windows renderer across views and allocate presentation buffers only for visible views. Dedicated GPU memory should scale as `O(1 + B)` rather than `O(V + B)`.
- **SIXEL support:** `TermControl` renders native SIXEL today; decide before cutover whether to support SIXEL alongside Kitty graphics or drop it explicitly.
- **Image replay on reattach ([#72](https://github.com/ningw42/Porchlight/issues/72)):** Keep live image placements when switching between warm pane views. Restoring images on a cold attach, including a reopened Backstage terminal, still depends on `herdr-core` replaying them.
