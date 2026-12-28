# Separate the terminal surface from the session and the WinUI view

Detaching a terminal view must not end the [terminal session](../../GLOSSARY.md#language). Previews and development tools also need a working terminal without a multiplexer. Put terminal behavior and rendering in a native Windows **terminal surface**, hosted by a reusable WinUI 3 **terminal view**.

## Projects

| Project | Language | Purpose |
| --- | --- | --- |
| `Porchlight.Terminal` | C++ | Terminal surface, Ghostty integration and rendering |
| `Porchlight.Terminal.WinUI` | C# | Reusable WinUI 3 control |
| `Porchlight.Terminal.Playground` | C# | Standalone development and qualification host |

The C++ surface calls `libghostty-vt` directly. The C# control uses P/Invoke over a small C interface for surface operations, not bindings to Ghostty or individual drawing calls. This keeps render-state traversal, text shaping and GPU work in native code while letting both hosts use an ordinary C# control. The Playground consumes the same control as the app at cutover; it owns specimens and diagnostics, not terminal behavior.

## Responsibilities

At cutover, `Porchlight.App` connects the view to a backend-neutral multiplexer attachment (see [ADR-0002](0002-multiplexer.md)). The Playground uses fixtures and ConPTY instead.

```mermaid
flowchart TD
    Host["Porchlight.App or Playground"] --> Transport["Byte source (multiplexer attachment, ConPTY, or fixture)"]
    Host --> View["Terminal view (WinUI 3)"]
    View -->|P/Invoke| Surface["Terminal surface (Windows, UI-agnostic)"]
    Surface --> VT["libghostty-vt"]
    Surface --> Renderer["Windows renderer"]
```

| Layer | Owns |
| --- | --- |
| Host app | Selects the session, local shell, or sample; wires the byte source to the view; applies settings; authorizes clipboard and link actions. |
| Byte source | Stream lifetime, transport framing, flow control and routing. Keeps backend metadata out of the terminal stream and never owns the local emulator or renderer. |
| Terminal view | XAML layout, presentation surface, focus, pointer capture, keyboard and IME plumbing, scrollbar chrome, and UI Automation. |
| Terminal surface | One local terminal instance, shared cell geometry for drawing and hit testing, gesture semantics (such as scrollback vs. mouse reporting), resize coordination, and frame scheduling. |
| `libghostty-vt` | VT parsing, primary/alternate grids, scrollback, terminal modes, render state, input encoding, and protocol replies. |
| Windows renderer | Font shaping and fallback, text/cursor/selection/image drawing, and GPU resources. Draws render state without interpreting VT or gestures. |

## Boundary Guidelines

- **Keep layers decoupled:** Neither the surface nor the WinUI view depends on `Porchlight.Core`, `Porchlight.Multiplexer`, or its adapters. The surface also builds without WinUI. Only the host connects a view to a byte source.
- **Separate output, input, and replies:** After initialization the surface consumes ordered VT bytes. It emits user input (including paste), automatic protocol replies and grid-size changes separately. Credit bytes on acceptance, not GPU presentation.
- **Keep policy in the host:** The surface raises requests (clipboard writes, link opens, title changes, bells) rather than executing OS actions directly. Disposing a view detaches or retires its surface without ending a persistent session.
- **Restore state in the surface:** Each surface owns its local terminal state, independent of the persistent session. Start empty for a local shell, consume an initial VT repaint for `herdr-core`, or restore a Ghostty snapshot directly without formatting it back to VT. Preserve both screens, scrollback and parser state, then continue with the first live byte.
- **Coordinate first presentation:** The renderer and view must reveal the intended screen and matching scrollbar together. An attachment grant, a decoded snapshot or a returned output callback does not prove a frame is visible. Respect synchronized output without guessing a reveal delay.

The trade-off is maintaining a native interface and owning Windows rendering and interaction instead of relying on a prebuilt control. Leave the build system, exact interfaces and graphics primitives to the [migration milestones](../roadmaps/terminal-surface.md).

## Appendix: Precedent and Feasibility

- **Precedent:** Porchlight’s current [Windows Terminal host](https://github.com/ningw42/Porchlight/blob/796f2ad4ba91323feb5ca6400d6c371eedb6b7ec/src/Porchlight.App/Native/ViewerHost.cpp#L56-L57) uses a similar split (`TermControl` → [`ControlInteractivity`](https://github.com/microsoft/terminal/blob/b2d88cbe42a12901d406f3d8bbe83216c253984f/src/cascadia/TerminalControl/ControlInteractivity.h#L7-L12) → [`ControlCore`](https://github.com/microsoft/terminal/blob/b2d88cbe42a12901d406f3d8bbe83216c253984f/src/cascadia/TerminalControl/ControlCore.h#L7-L11)), except our surface leaves connection ownership to the host. `herdr-app` likewise pairs [`libghostty-vt`](https://github.com/herdrdev/herdr-app/blob/3b155aa71d8945d8fc3c5fbeb2be9ac711ce7885/src/vt.rs#L1524-L1529) with [its own renderer](https://github.com/herdrdev/herdr-app/blob/3b155aa71d8945d8fc3c5fbeb2be9ac711ce7885/src/terminal.rs#L2890).
- **Capability alignment:** `herdr-core` [sets `TERM_PROGRAM=ghostty` by default](https://github.com/herdrdev/herdr-core/blob/v0.1.23/crates/herdr-core/src/api/run.rs#L237-L268), leading tools such as [Pi](https://github.com/earendil-works/pi/blob/v1.10.0/packages/tui/src/terminal-image.ts#L109-L115) to emit Kitty graphics and expect Ghostty key modes; the core [leaves graphics acknowledgements to capable viewers](https://github.com/herdrdev/herdr-core/blob/v0.1.23/crates/herdr-core/src/relay.rs#L1-L8). A [Kitty-to-SIXEL bridge](https://github.com/ningw42/Porchlight/issues/71) would only cover live images.
- **Ghostty on Windows:** Upstream [closed the Windows app port](https://github.com/ghostty-org/ghostty/discussions/2563#discussioncomment-18856338) and keeps [`ghostty.h`](https://github.com/ghostty-org/ghostty/blob/c390e717dcda5a6ea85895c5bb3de9b768de85f2/include/ghostty.h#L1-L11) internal to macOS, while supporting `libghostty-vt` with stable C ABI releases and [prebuilt x64/ARM64 DLLs](https://release.files.ghostty.org/libghostty-vt/1.1.0/SHA256SUMS).
- **Verified vs. open:** A headless C++ check on Windows ARM64 and emulated x64 verified split UTF-8/VT input, cursor replies, mode-dependent key encoding (including Win32 vs. Kitty precedence in 1.1.0), and WIC-decoded multipart Kitty PNG placements. WinUI rendering, IME, accessibility, native x64 hardware, performance, and `herdr-core` image replay on reattach ([#72](https://github.com/ningw42/Porchlight/issues/72)) remain unproven.
- **Cold attachment:** The [Rex prototype (#260)](https://github.com/ningw42/Porchlight/issues/260#issuecomment-8148089920) restored both screens through VT, yet `TermControl` could show primary history or a blank first frame during a held synchronized update even after its buffer and scrollbar agreed. Qualify the replacement renderer before shipping interactive Rex support.
