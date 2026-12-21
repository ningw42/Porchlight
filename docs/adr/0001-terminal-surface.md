# Separate the terminal surface from the session and the WinUI view

Detaching a terminal view must not end the [terminal session](../../GLOSSARY.md#language). Previews and development tools need a working terminal without a multiplexer. For the replacement viewer, isolate terminal behavior in a reusable Windows **terminal surface** backed by `libghostty-vt` and an internal Windows renderer, hosted first by a WinUI 3 **terminal view**.

## Responsibilities

For live sessions, `Porchlight.App` connects the view to a backend-neutral `Porchlight.Multiplexer` attachment (see [ADR-0002](0002-multiplexer.md)). The diagram shows dependency direction, not concrete package, DLL, or type names.

```mermaid
flowchart TD
    Host["Host app (Porchlight or tool host)"] --> Transport["Byte source (multiplexer attachment, ConPTY, or fixture)"]
    Host --> View["Terminal view (WinUI 3)"]
    View --> Surface["Terminal surface (Windows, UI-agnostic)"]
    Surface --> VT["libghostty-vt"]
    Surface --> Renderer["Windows renderer"]
```

| Layer | Owns |
| --- | --- |
| Host app | Selects the session, local shell, or sample; wires the byte source to the view; applies settings; authorizes clipboard and link actions. |
| Byte source | Stream lifetime, transport framing, flow control, and routing to a local process or a terminal session. Knows neither Ghostty nor rendering. |
| Terminal view | XAML layout, presentation surface, focus, pointer capture, keyboard and IME plumbing, scrollbar chrome, and UI Automation. |
| Terminal surface | One local terminal instance, shared cell geometry for drawing and hit testing, gesture semantics (such as scrollback vs. mouse reporting), resize coordination, and frame scheduling. |
| `libghostty-vt` | VT parsing, primary/alternate grids, scrollback, terminal modes, render state, input encoding, and protocol replies. |
| Windows renderer | Font shaping and fallback, text/cursor/selection/image drawing, and GPU resources. Draws render state without interpreting VT or gestures. |

## Boundary Guidelines

- **Keep layers decoupled:** Neither the surface nor the WinUI view depends on `Porchlight.Core`, `Porchlight.Multiplexer`, or its adapters. The surface also builds without WinUI. Only the host connects a view to a byte source.
- **Separate output, input, and replies:** Byte sources feed ordered raw VT bytes into the surface. The surface emits user input (including paste), automatic protocol replies, and grid-size changes separately, and credits bytes once accepted rather than waiting for GPU presentation.
- **Keep policy in the host:** The surface raises requests (clipboard writes, link opens, title changes, bells) rather than executing OS actions directly. Disposing a view detaches or retires its surface without ending a persistent session.
- **Account for dual VT state:** `herdr-core` maintains the session’s persistent Ghostty screen and sends an initial VT repaint followed by live bytes on each [attachment](../../GLOSSARY.md#language). Each attached surface still keeps its own local `libghostty-vt` state for live updates, viewport scrolling, selection, and mode-aware input.

The trade-off is owning Windows rendering and interaction instead of relying on a prebuilt control. Concrete project layouts, APIs, and graphics primitives belong to per-milestone specs (see the [migration roadmap](../roadmaps/terminal-surface.md)) rather than this ADR.

## Appendix: Precedent and Feasibility

- **Precedent:** Porchlight’s current [Windows Terminal host](https://github.com/ningw42/Porchlight/blob/796f2ad4ba91323feb5ca6400d6c371eedb6b7ec/src/Porchlight.App/Native/ViewerHost.cpp#L56-L57) uses a similar split (`TermControl` → [`ControlInteractivity`](https://github.com/microsoft/terminal/blob/b2d88cbe42a12901d406f3d8bbe83216c253984f/src/cascadia/TerminalControl/ControlInteractivity.h#L7-L12) → [`ControlCore`](https://github.com/microsoft/terminal/blob/b2d88cbe42a12901d406f3d8bbe83216c253984f/src/cascadia/TerminalControl/ControlCore.h#L7-L11)), except our surface leaves connection ownership to the host. `herdr-app` likewise pairs [`libghostty-vt`](https://github.com/herdrdev/herdr-app/blob/3b155aa71d8945d8fc3c5fbeb2be9ac711ce7885/src/vt.rs#L1524-L1529) with [its own renderer](https://github.com/herdrdev/herdr-app/blob/3b155aa71d8945d8fc3c5fbeb2be9ac711ce7885/src/terminal.rs#L2890).
- **Capability alignment:** `herdr-core` [sets `TERM_PROGRAM=ghostty` by default](https://github.com/herdrdev/herdr-core/blob/v0.1.23/crates/herdr-core/src/api/run.rs#L237-L268), leading tools such as [Pi](https://github.com/earendil-works/pi/blob/v1.10.0/packages/tui/src/terminal-image.ts#L109-L115) to emit Kitty graphics and expect Ghostty key modes; the core [leaves graphics acknowledgements to capable viewers](https://github.com/herdrdev/herdr-core/blob/v0.1.23/crates/herdr-core/src/relay.rs#L1-L8). A [Kitty-to-SIXEL bridge](https://github.com/ningw42/Porchlight/issues/71) would only cover live images.
- **Ghostty on Windows:** Upstream [closed the Windows app port](https://github.com/ghostty-org/ghostty/discussions/2563#discussioncomment-18856338) and keeps [`ghostty.h`](https://github.com/ghostty-org/ghostty/blob/c390e717dcda5a6ea85895c5bb3de9b768de85f2/include/ghostty.h#L1-L11) internal to macOS, while supporting `libghostty-vt` with stable C ABI releases and [prebuilt x64/ARM64 DLLs](https://release.files.ghostty.org/libghostty-vt/1.1.0/SHA256SUMS).
- **Verified vs. open:** A headless C++ check on Windows ARM64 and emulated x64 verified split UTF-8/VT input, cursor replies, mode-dependent key encoding (including Win32 vs. Kitty precedence in 1.1.0), and WIC-decoded multipart Kitty PNG placements. WinUI rendering, IME, accessibility, native x64 hardware, performance, and `herdr-core` image replay on reattach ([#72](https://github.com/ningw42/Porchlight/issues/72)) remain unproven.
