# Testing Porchlight

Run commands from the repository root with PowerShell 7.4+ and the .NET 10 SDK for your Windows host (`ARM64` or `x64`).

## Unit and transport tests

`Porchlight.Multiplexer.Tests` exercises the contract. `Porchlight.Core.Tests` covers shell logic and settings without a gateway. `Porchlight.Multiplexer.HerdrCore.Tests` exercises the adapter using private fake pipes and `Porchlight.FakeHc`. No suite requires a running `herdr-core`:

```powershell
dotnet test tests/Porchlight.Multiplexer.Tests/Porchlight.Multiplexer.Tests.csproj
dotnet test tests/Porchlight.Core.Tests/Porchlight.Core.Tests.csproj
dotnet test tests/Porchlight.Multiplexer.HerdrCore.Tests/Porchlight.Multiplexer.HerdrCore.Tests.csproj
```

## Terminal foundation

Use the [Playground build prerequisites](../build-and-run.md#terminal-playground). The standalone C++ test target needs only MSBuild and the native toolchain: in a Visual Studio developer shell you can substitute `msbuild` for `dotnet msbuild`. It does not restore any managed projects. The second command runs the controller and dependency checks against the real DLLs without initializing XAML.

```powershell
dotnet msbuild src/Porchlight.Terminal/Porchlight.Terminal.proj -t:Test
dotnet test tests/Porchlight.Terminal.WinUI.Tests/Porchlight.Terminal.WinUI.Tests.csproj
```

Build and run on the host’s native architecture. Repeat on the other architecture on its own hardware.

- `SurfaceTests.exe` checks ABI v8 layouts, keyboard protocol precedence, repeat suppression, DECSET 1004 edges, appearance changes, DPI reflow, scrollback and viewport scrolling, including offscreen BGRA8 pixels on strict WARP and automatic device selection. Unicode checks cover cluster placement, script shaping, ink fitting, explicit underline colors and cursor replay. It also restores synthetic snapshots across arbitrary chunk boundaries, checks READY pixels and progress, and verifies reflow, parser continuation, live-only replies and fault handling. Kitty checks cover WIC decoding across COM apartments, upload limits, disabled indirect transfers, layering, clipping, alpha and incremental image restoration. A WARP composition target checks the first successful submission, inverse scale, held output and in-place resize without a window. Keep [the shared specimen](fixtures/TerminalSpecimen.vt) byte-exact (UTF-8, no BOM or trailing newline).
- `GraphicsTests.exe` links the same native objects with test-controlled device creation, DirectWrite factories, font collections and rendering preferences. It checks missing-font fallback, measurement failure and retry, real WARP pixels, concurrent VT ingestion, delayed snapshot inspection, cancellation, device loss and teardown without changing desktop settings. Filtered system fonts exercise glyph fallback and missing glyphs. The suite checks both modern and forced legacy color paths on supported hosts, bounded text caching and sibling draws during shaping. The image tests inject decode and upload failures and verify cache sharing, eviction, concurrent mutations and bitmap release. It reports hardware rendering separately when a D3D11 hardware device is available.
- `Porchlight.Terminal.WinUI.Tests` drives one-shot frame ticks with real WARP offscreen targets. It checks explicit starts, delayed restoration and cancellation, appearance recovery, synchronous worker replies, and committed frame pixels, revisions and scrollbar ranges through alternate-screen exit and scrolling. Raw layout probes exercise physical key and character correlation, dead keys, AltGr, repeats, releases and paste lifetimes against the real encoder. Check cursor pixels and loss of effective focus on hide, cover, unload, failed measurement, deactivation and keyboard focus loss, including reentrancy and blocked replies. The Kitty specimen compares each frame to a text-only control and checks that two surfaces can reuse image ID 1. The Unicode specimen checks CJK, combining marks and text versus emoji presentation across DPI and font changes, plus block-cursor replay from either half of a wide glyph. The suite verifies ABI v8 layouts and ordinals, the native DLL import allowlist (no `user32`) and the absence of managed Ghostty, WIC, DirectWrite, Win2D, clipboard and launcher dependencies.

For IME composition, the native suite checks atomic UTF-16 edits, keyboard bytes across protocols, reset epochs and held output. Compare WARP pixels with measured pre-edit ranges, including wide owners, clipped carets, semantic clauses and interim blocks. Windowless tests drive a scripted transitory document through the real surface, WARP and a controlled dispatcher. They check partial commits, synchronous flush and refusal, protected paste, ownership, revocation and matching presented geometry. The packaged ConPTY probe checks fixed UTF-8 commits, passed arrows and a paste sentinel at the child. These checks do not qualify a live Windows IME.

For selection, native tests cover atomic and fractional scrolling, stale presses, tracked anchors, wrapped and rectangular extraction, edge activation and capped acceleration at 100/125/150/200% scale. WARP checks wide owners, contextual shaping, contrast, layering and pixel restoration. Managed tests use a manual pointer clock, timer and capture leases to check cancellation and selection/scroll commits. They check the Playground’s split word, box columns and final `END` marker without XAML or desktop input.

For copy, the native suite checks trimmed text, direct retries and immutable pointer snapshots. The windowless controller checks both shortcuts, release-only copying, right-click arbitration and handler revocation. The Playground policy tests substitute the final Windows operation, including a failed write; they never access the system clipboard.

For OSC 8, WARP checks the underline, bounded target tables and restored scrollback. Windowless tests pause between draw and commit, replace targets before press or release, interrupt capture and exercise stationary modifiers. The real Playground handler runs with a recording launcher. The **Mouse** specimen checks that Ctrl+click reports to the program and Ctrl+Shift+click reaches the recording launcher instead. Only an [attended check](#attended-clipboard-and-hyperlink-checks) should open a browser.

For OSC 52, native tests split mixed clipboard protocols and queries at every byte, including restored prefixes, cancellation and payload limits. Controller tests interrupt admission and reenter delivery during pointer copy. The Playground specimen runs against recording write and clear operations, never the system clipboard.

For paste, the native suite checks exact newline and bracket framing, embedded end markers and mode changes during buffer retry. Windowless tests delay and fail clipboard reads, change focus, mode or destination and exercise one-use consent. The packaged ConPTY child expects a plain sentinel immediately after dismissal, then checks bracketed and approved unbracketed bytes.

For mouse reporting, native tests cover effective tracking and format changes, chords, Shift overrides, wheel carry and the exact 120-unit threshold per application wheel report or alternate-scroll arrow. Headless controller tests check capture, reentrancy, pointer provenance and the Playground fixtures. Packaged ConPTY checks raw VT at input CP 65001 (legacy column 95 survives, 96 is suppressed, UTF-8 and SGR survive), SGR-derived Win32 mouse records and the interactive probe’s child receipts.

The managed suite also exercises blocked writes, reply overflow, resize races, drain-gated close and startup faults with a scripted console. The packaged ConPTY runs the bundled Windows PowerShell probe, including a descendant with a separate console to check Job Object cleanup. Before and after a resize from 100% to 150% scale, the child checks the shell identity, cell and grid dimensions, text area pixels and Kitty acknowledgements. The test checks the resulting offscreen pixels, not just the replies.

### IME checks

[M5.6](https://github.com/ningw42/Porchlight/issues/334) requires the integrated [Playground matrix](https://github.com/ningw42/Porchlight/issues/339). Run the three-project [build](../build-and-run.md#terminal-playground) and both terminal suites above. To isolate receipts, ABI/imports and real Windows text services on a windowless STA:

```powershell
dotnet test tests/Porchlight.Terminal.WinUI.Tests --no-build --logger 'console;verbosity=detailed' `
    --filter 'FullyQualifiedName~TerminalInputTests.Tsf|FullyQualifiedName~AssemblyBoundaryTests|FullyQualifiedName~ConPtyTests'
```

- Compare the **sink**, not screen echo. After the second TSF client's writer returns, normal dispatch must deliver the commit before the passed arrow. Separately, `TsfForcedReadOnlyRefusalPassesTheKeyOnceButRejectsPasteUntilAsyncCompletion` deliberately dispatches inside read-only `OnEndEdit`: arrow once, then async commit once; paste and confirmation both `Ineligible`, nothing queued. Neither case measures refusal frequency in WinUI.
- `TsfRightEdgeRangeMatchesThePaintedOverlayAndCancellationRestoresTheRow` compares the requested range with changed WARP pixels, the collapsed end with the painted bar at the grid edge, and the entire cancelled frame with the original. `CompositionProbeReceivesOnlyCommitsAndPassedKeysInDispatchOrder` checks a packaged ConPTY child with scripted edits. These are controls, **not live passes**.
- Run the separately authorized [desktop regression](#playground-desktop-regression) to completion before any attended work. It checks presented pixels, child Win32 records and Kitty sequences, focus and fixed paste receipts. It does not drive the IMEs.

#### Attended setup and focus (G0.1)

**Human-operated, explicit permission only.** Launch `& $exe` yourself. Use only the fixed specimens, with both clipboard switches off. No preference changes, injected input, saved screenshots, input logs or clipboard inspection. Real clipboard and dictation each need separate permission. Skip unavailable equipment and unapproved actions.

1. Choose **IME** in the bottom tool row, select the matching fixed sample for A (default 日本; choose 中文 for Chinese) and focus the grid. Verify A starts at zero bytes and zero sends. Changing the sample or choosing **IME** afresh replaces both views and clears **Sibling**. **Switch view** instead unloads and retains the current view and its counters. Click the grid again after switching. A and B compare exact keyboard bytes; unexpected traffic latches **mismatch**. Read the **A/B · bytes · sends** line below **User input** (maximize if clipped). Check intermediate totals and sends, not just the final total.
2. Repeat focus, conversion, placement and interruption checks with Microsoft Pinyin, Bopomofo, Japanese and Korean. Check the inline spelling, target highlight, caret or interim block and OS candidates. Compose separately in **Sibling**: only the TextBox should change. Refocus and type immediately. Check previews and cancellation on both views, but commit only the selected sample on A and the Korean sequence on B. Check the other receiver stays unchanged. Repeat the handoff for emoji and, if authorized, dictation; other combinations of view and committed text need a matching receiver and remain pending.
3. For structural evidence use non-breaking debugger tracepoints, not text or key dumps. Check `TsfDocument.Open` uses default activation (0) and `GetWnd` returns the focused child, never the owner. `TerminalView.BindTextServices` uses the owner to validate the active window and child relationship; `TextLayout` uses it for minimized state, client bounds and screen origin. Check `TsfEdit.Read` for Korean interim selection (`fInterimChar`, no active end). Compare alternative activation flags only in separate processes. Mark anything not observed pending.

#### Receipts and ordering (G0.2)

| Where | Fixed action and required receipt |
|---|---|
| A · 中文 / 日本 | With Pinyin or Bopomofo convert to 中文; with Japanese convert にほん to 日本. First cancel with Escape, then separately Backspace to empty: zero sends. Confirm once from the keyboard (IME-consumed Enter for Japanese; use the IME's conversion key, not literal spelling, for Chinese), then by candidate click. Expect 6/12 then 12/12, one send per full commit, no CR. For Japanese also commit just 日 and cancel the rest: 3/12 once. |
| B | Korean `gksks` → 하난, then a **passed** Right. Require 6 text bytes followed by exactly one arrow (9/9); no interim suffix leak. Check **early arrow** against the dispatch rule below. |
| A · 😀 / 中文 | With Win+. pick the exact grinning face twice: 4/8 then 8/8. With separate voice permission on a prepared Chinese layout use Win+H for the fixed 中文 specimen; require 6 bytes once, no preview bytes. Do not enable a service or change punctuation settings. |
| A · é / @ | Use a real dead acute + e, and separately a physical Alt+Numpad 0233 (not top-row digits) for é: 2/4 then 4/4 per fresh run. On a German layout AltGr+Q produces @: 1/2 then 2/2. Verify the Alt-scan and scan-zero cases separately as described below. |
| **IME probe** | At `IME READY` send 日本, 한, Right twice, 字 twice, then ! without extra Enter. Require `IME DONE` and exit 0. This checks the same child byte sequence as the scripted test, not a forced refusal or proof of input provenance. |
| **Key probe** | With a plain K layout, at `WIN32 READY` and again at `KITTY READY` give one press, one repeat and one release. Require PRESS → REPEAT → next READY. At `FOCUS READY` run the [two focus cycles](#playground-desktop-regression), refocusing the terminal grid after **Show terminal** and again after **Uncover**. Require exit 0. The probe rejects a second repeat. If physical timing cannot produce exactly one, record the failed attempt and keep the physical case pending; report the posted-key run separately. |

- **Alt-scan:** start a fresh A · é run with a physical numeric keypad and Num Lock already on. Hold left Alt, enter 0233 on the keypad, then release Alt. In `TerminalInputCoordinator.CharacterReceived`, use a non-breaking tracepoint conditioned on `scanCode == 0x38` in the `AltNumber.Composing` branch. Require the branch hit and one matching 2/4-byte send. Record only hit/miss and receipt, never character or key values. A scan-zero delivery does not verify this path.
- **Independent scan zero:** on a fresh A · é run, try é via the Win+. symbol picker, then Alt+0233 on the keypad. Require a first TSF commit, then an independent `SurfaceController.CharacterReceived` with scan zero, and 2/4 → 4/4 in two sends. The picker and keypad can use different paths across systems; leave any unobserved path pending.

At the real WinUI dispatch, correlate `SurfaceController.FlushComposition` (site, active/pending, request and session HRESULTs when requested) with receiver order and shortcut handling. No pending edit means no sync request. On successful flush a commit **must precede** the passed key or shortcut. Only a matching synchronous refusal permits an early key/shortcut; async text and the passed event must each arrive once, without replay. A missing trace is not proof of refusal. Never excuse extra, missing or stale input.

With **separate clipboard permission**, run [copy and paste checks 1–3](#attended-clipboard-and-hyperlink-checks) as a baseline. For composition use the writable **OSC 52** grid with both switches off, not the read-only **Selection** sample. Repeat Ctrl+C (with a selection made before composing, then without one) and Ctrl+V during a preview and after a partial commit. Check the selection still exists at dispatch for the copy case. Require no cancelled suffix or duplicate prefix. A handled shortcut sends no terminal key; without a selection a passed Ctrl+C sends one control byte. Check focus loss, dismissal and a single approved delivery against the fixed **TUI probe** sequence.

**OSC 52 counts bytes only.** For a live pass, verify the same interaction at a fixed receiver or with non-breaking tracepoints at `Specimen.SendUserInput` and the shortcut handler. Compare each input kind and exact bytes to the fixed expectation in memory; record only match/mismatch and relative order. Require the finalized prefix before the handled shortcut or passed key on successful flush, no suffix, and only the authorized paste after approval. A count alone or a separate TUI probe run does not establish that order; leave unverified combinations pending.

The UI hides a resolved warning and does not toggle handler registration. Use `RejectedPasteConsumesTheTicketButCanBeApprovedOnceAfterMovingFocus` and `CompositionDrainCannotMoveAPasteGestureToAReplacementHandler` for second-use and registration controls, not as live evidence. Unresolved ordering must block both paste and confirmation immediately (`Ineligible`); no deferred payload. Force refusal only in the isolated control above.

#### Candidate placement (G0.3)

- Choose **Right edge** before composing. Compare the painted range and caret to the actual candidate UI, including after a move without resize, maximize/restore and a round trip between different scales and negative screen origins. Check for occlusion, border offset or double scaling. At `TsfDocument.GetTextExt` compare both nonempty and collapsed requests in screen pixels. A collapsed bar stays inside the grid. Do not infer a request the IME never made.
- **Resize control:** without typing, choose **Right edge** windowed and maximize. Repeat from maximized and restore. The blue band is ordinary VT content: it can keep its old width on growth and wrap on shrink. Repeat the same size transitions with an active preview. It may stop shifting when there is space to its right. Compare the anchor to the reflowed cursor and cancellation to the matching no-IME frame (`TsfRightEdgeCancellationMatchesTheSameResizeWithoutComposition`), not to a freshly painted band. Click **Right edge** again to target the new margin.
- Check left shift, then narrow the window and repeat the fixed preview until wider than the grid. Keep the caret visible and wide cells intact. Cancel to restore the underlying row. Repeat with **Hide cursor**: the anchor still works. During preview scroll into history with the wheel, then return to bottom. Check minimized/restored too. Known invisible or fully clipped text returns success, empty bounds and clipped; a pending edit or stale viewport returns `TS_E_NOLAYOUT`. Check `OnLayoutChange` and matching bounds on recovery.
- During a preview click **Hold sync**, edit and commit or cancel. Pixels must freeze, not delivery. Mismatched document offsets must not reuse the old bounds. **Release sync** must reveal the correct row and refresh placement. If focus was lost instead, record an interruption, not a held-edit pass.

#### Interruption (G0.4)

On fresh runs interrupt both an unsettled preview and a partial commit with **Sibling**, Alt+Tab, **Switch view** (unload), hide/show, cover/uncover, **Reset**, **Split RIS**, and replacement via **IME** (disposal). **Reset** resets the same binding; **Split RIS** writes ESC and c separately on a worker. **Reset and replay** changes specimens, not this reset test. Trace the first revocation: clicking **Hide terminal**, **Cover**, **Switch view** or **IME** may move focus before the click handler runs. A switch also hides the view before unloading it. If focus loss already cancelled the edit, record the observed handoff but leave the isolated hide, cover, unload or disposal case pending.

Check the receiver before and after each edge: a delivered prefix remains once, only at its original sink. A still-queued accepted prefix survives focus loss to that live sink, but not reset or retirement. Check immediate fresh typing and release of any old press: no cancelled suffix, stale callback, duplicate or stray release. The IME receivers use legacy VT, so silence cannot prove release suppression. Require a separate release-reporting observation across the interruption or mark that live case pending. The windowless `CompositionResetDropsAcceptedInputAndPressBeforeUiNotification` controls the pre-dispatch race with Kitty reporting enabled; the ordinary Key probe does not exercise it.

Report on [#334](https://github.com/ningw42/Porchlight/issues/334): commit, native architecture, OS/SDK and IME versions, display origins/scales, scenario, redacted event order, both statuses or not requested, receipt/pixel assertions and pass/fail/pending with reason. Separate automated, forced, and operator evidence. Leave M5.6 open until all required checks pass.

### Playground desktop regression

**Explicit desktop-input opt-in required.** This automated suite activates its own window and posts keyboard messages. It does not inject pointer input, access the clipboard, open links, change Windows settings or save screenshots. On an unlocked Windows 11 desktop (24H2 or later, with hardware D3D11), [build the Playground and set `$exe`](../build-and-run.md#terminal-playground), then run `.\tests\smoke\TerminalPlayground.ps1 -Exe $exe -Verbose`. Leave the Playground in the foreground, Caps Lock off and the keyboard and pointer idle. The script uses UI Automation and in-memory `PrintWindow` samples to check physical panel bounds excluding the reserved column, live glyph and palette changes, reflow, a scrollbar page gesture, hidden replies and replay.

The script builds a temporary C++/WinRT probe with the host MSVC tools. Windows Graphics Capture starts on the Playground HWND before cold attachment. Every delivered terminal region must follow the sequence specimen → unbound blue host → released alternate with both live swatches → primary with bottom thumb → line `0001` with top thumb. A blank, early or out-of-order frame fails the run. The probe requires the whole reserved column to stay host blue while waiting and show the disabled track on the first alternate frame. It measures both ends of the magenta thumb against the top or bottom of the track. These brushes style the actual XAML scrollbar only in the Playground. No screenshots are saved. Run the same suite on each target and report pending architectures separately.

For **Unicode**, the script checks one composed frame. Vertical bars must align after ASCII, wide CJK with halfwidth kana, and two hearts. Only the VS16 heart adds red to the requested green-on-black ink. The focused block over `界` must match the explicit contrast sample below it, with blank neighbors and an orange SGR 58 underline under the marked text.

For **Kitty PNG**, the script samples the composed eight-column, three-row patch and both text markers together. **Clear** removes the red placement; **Redraw ID** restores it without uploading again. **Switch view** reveals a second terminal view whose surface has no image with ID 1. Upload **Blue PNG** there, switch back to red, then replace it with blue. **Delete** frees the image on the first surface: redrawing fails there while the second view stays blue.

For **Selection**, UI Automation checks the read-only controls, measured split in `softwrap`, fullscreen availability during a synchronized hold and after release, and first visible row after scrolling one row and then to the bottom. The committed offset and thumb must agree. **Inspect** must be absent on both live and exited ConPTY probes. These checks do not exercise a physical gesture.

For **OSC 8**, check the presented link label and plain-text control with paste disabled. Cycle **Copy on selection** and **Allow OSC 52 writes** independently through all four states on that read-only sample, starting and ending with both off. **OSC 52** must show the instructions, enable both paste samples and start with no traffic. Never automate **w**, **c** or link activation. The script checks diagnostics and notices for fixture payloads and raw targets without printing the offending text.

For protected paste the **TUI probe** uses only fixed samples. Both actions must appear with a generic warning before traffic changes. After **Dismiss**, the child must receive the plain sample next, then its bracketed form. **Paste anyway** must deliver the encoded unsafe sample exactly once. Check the child markers and cumulative paste bytes (0 → 10 → 32 → 40), not just the warning closing.

The script posts `WM_KEYDOWN` and `WM_KEYUP` for **K** to the focused input site of the verified foreground Playground. Use a layout where unmodified **K** types `k`. The probe must receive exactly one `k` through WinUI character translation. Other letters use direct `WM_CHAR` commits; modifiers and layouts are checked headlessly. To try the probe manually: wait for **READY**, type **k** (echo after an automatic reply), choose **Unsafe sample → Dismiss**, click **Paste sample** twice (plain, then bracketed), choose **Unsafe sample → Paste anyway** and wait for **PASTE approved**. Type **a**, resize, type **r** to redraw with the new dimensions, **b** to return and **q** to exit with code 23. Check the primary sentinel and scroll to line 0001. On fresh probes **d** starts an independent descendant; the script checks for surviving probe, descendant or console host processes after pane and window close. No automated step reads or changes the clipboard.

On a fresh **TUI probe**, type **i**. The child checks the replies to `CSI 16 t`, `CSI 14 t`, `CSI 18 t` and a Kitty capability query, then transmits a PNG. Only after the upload acknowledgement does it draw `BEFORE`, `AFTER` and `SIZE columns×rows width×height`. Compare the dimensions to the Playground counters. The desktop suite checks the red patch and marker ink in the same frame. OpenConsole itself requests device attributes at startup and can request cursor position on resize.

**Key probe** uses the shell’s Win32-capable transport. The script posts a plain **K** down, repeat and up twice, waiting for child acknowledgments. The child checks console records first, then exact Kitty sequences with flags 10. ConPTY can request focus reports before WinUI first focuses the view, so the initial count may include one focus-in. For a manual run at `FOCUS READY`, hide the terminal, choose **Show terminal**, then click the grid to refocus it and wait for `VISIBLE`. Choose **Cover**, then **Uncover**, refocus the grid again and wait for `FOCUS DONE`. Each cycle must deliver one DECSET 1004 loss/gain pair through ConPTY (12 additional focus bytes total), with no change to keyboard, paste or reply counts. Keep the Playground foreground throughout; activation is discovered by the view.

For **Mouse**, UI Automation checks SGR and alternate-scroll markers, pointer traffic and the idle **Ctrl+wheel bubbled** counter. **Mouse probe** must reach `SGR MOUSE READY` and exit cleanly on **q**. These checks do not establish physical routing or bubbling.

### Attended clipboard and hyperlink checks

**Separate opt-in, human-operated on native hardware.** These steps overwrite and clear the Windows clipboard and open a browser. Use a disposable desktop, an unsaved plain-text scratch document and the fixed Playground specimens only. If these effects are not authorized, stop and mark the checks pending. After automation exits, launch `& $exe` yourself. Do not inject input, change preferences, save screenshots or record clipboard contents or target URIs. Expect only counts and outcomes in diagnostics and notices.

1. **Copy.** Start with both switches off. In **Selection**, double-click either half of `softwrap`. Ctrl+Shift+C must keep the highlight. Paste into scratch and check for one joined word. Copy a different marker from scratch, then Alt+Tab back without disturbing the selection. Ctrl+C must clear the highlight and replace the marker with the same joined word. Verify by pasting again. In **TUI probe**, check that **Inspect** is absent at `READY`, type **q**, then verify it stays absent at `Exited 23` while copying a selected history word still works.
2. **Right-click.** Open **OSC 52** with writes still off. Click the grid and press Ctrl+C without a selection: **Keyboard** must increase by one. Select `press` and right-click: expect a copy, no paste and no highlight. Right-click again: **Paste** increases by five. Turn on **Copy on selection**, select a different word and release. Verify the copy in the scratch document and retained highlight. Right-click must paste that word once and clear the highlight. Turn copy on selection off.
3. **Paste.** Stay in **OSC 52**: this writable specimen counts input without executing it. After turning off **Copy on selection**, copy `abc` from scratch without a newline and click the grid to refocus it. Ctrl+V and Ctrl+Shift+V must each add three paste bytes. Copy two lines, `a` and `b`, with one line break and no trailing newline. Refocus the grid and press Ctrl+V → **Dismiss**: no bytes added. Refocus the grid and press Ctrl+V → **Paste anyway**: three bytes added once. Refocus the grid, press Ctrl+V again and choose **Hide terminal** → **Show terminal**: the warning must disappear without a send.
4. **Program writes.** After showing the terminal, put a disposable marker on the clipboard. With **Allow OSC 52 writes** off, click the **OSC 52** grid to refocus it and type lowercase **w** then **c**. Verify **Keyboard** increases by two before pasting into scratch to check that the marker survived. Enable **Allow OSC 52 writes**, refocus the grid and type **w**. Expect **Copied** and the [fixed specimen text](../build-and-run.md#terminal-playground) when pasted into scratch. Refocus the grid and type **c**: expect **Cleared** and nothing to paste. Turn permission off before switching specimens.
5. **Explicit links.** In **OSC 8**, hold and release Ctrl over **Example site** on the first row without moving the pointer. The hand and underline must appear and disappear together. Check for an ordinary cursor outside the grid and over the plain-text address on the third row, even with Ctrl held. Ctrl+click **Local file** on the second row: expect **Link blocked**, no opener or selection. Ctrl+click **Example site**: expect one browser navigation to the example site and **Link opened**, without starting a selection.
6. **Mouse tracking.** Choose **Mouse** at the live bottom. Ctrl+click **Example site** on the first row: expect SGR pointer traffic and no launch. Hold Ctrl+Shift over the same label: expect the hand and underline. Ctrl+Shift+click must open the same web page once without additional pointer bytes or a selection.

Record `git rev-parse HEAD`, native OS and process architecture (`[Runtime.InteropServices.RuntimeInformation]::OSArchitecture` and `::ProcessArchitecture` in native PowerShell), `dotnet --info` host architecture, configuration, commands and outcomes in the [M5.5 qualification record](https://github.com/ningw42/Porchlight/issues/326) or linked PR. Report the Playground build, native/offscreen suites, managed/packaged ConPTY tests, automated desktop run and each attended result separately for ARM64 and x64. Mark missing checks **pending** or cite an explicit waiver. Neither emulation nor automation qualifies a physical gesture.

### Attended mouse reporting checks

**Separate opt-in, human-operated on native hardware.** Launch `& $exe` yourself. Use only the fixtures below, not a live shell. Keep Windows preferences unchanged. Never inject pointer input, save screenshots or log input. Compare changes in **Pointer** (bytes), **Last pointer** (specimen only) and **Ctrl+wheel bubbled** (events) over the text grid, away from the scrollbar.

1. **Mouse probe** — At `SGR MOUSE READY`, click left, middle, right, X1 and X2. Check the child’s numbered reports: `ESC[<button;column;rowM` on press, lowercase `m` on release, one-based cells, buttons 0/1/2/128/129. Hold left, add right, move, release right and move again. Expect both button transitions and drag codes 34 then 32. Keep left down, drag outside the grid and move parallel to an edge across distinct rows or columns. Expect motion reports as the edge cell changes, not for every movement past it. Release outside the window and check for the final release. On a second drag, add Shift mid-drag for +4 without switching to selection. Type **q** to exit.
2. **Mouse** — This starts a fresh SGR 1002 specimen with history and `CSI >1s`. Shift+left drag selects locally even if Shift is released mid-drag. Shift+Alt+left drag a rectangle across the aligned `alpha` columns; verify via **Inspect**. Shift+wheel scrolls history per the current Windows setting. Expect no pointer bytes for these overrides or clicks in history. Return to **Bottom**, Shift+drag a fresh selection and release the button and Shift. Verify an unmodified wheel report leaves it highlighted, then an ordinary press clears it.
3. **Hover** — Enable 1003, Shift+drag a fresh selection and release the button and Shift. Move between cells without pressing. Expect code 35 once per cell, silence within it and a new report on leaving and re-entering the same edge cell. The selection must stay highlighted through these reports until an ordinary press clears it.
4. **Wheel and bubbling** — Choose **Mouse** again. Roll up/down and left/right (64/65 and 66/67, press only). Ctrl+wheel adds 16 and leaves the ancestor count unchanged. While dragging a local selection on the primary screen, Ctrl+vertical wheel instead scrolls locally when enabled. Release the button and choose **Alt scroll**: Ctrl+wheel now increments the count without pointer bytes or zoom.
5. **Alternate scroll** — In **Alt scroll**, vertical detents give `ESC[A` / `ESC[B`; **App cursors** gives `ESCOA` / `ESCOB`. Expect three pointer bytes per step, not keyboard traffic. Horizontal, Shift+wheel and **1007 off** give no arrows. Repeat wheel, bubbling and alternate-scroll checks with a precision touchpad. Start with tiny movements: partial gestures should accumulate without an immediate report, local scroll or zoom. Continue until reports appear. Fast swipes should produce multiple reports or arrows. Reverse direction and switch modes; check for stray steps from the previous gesture.

Record commit, native architecture, device and outcome per check. Mark every untested device or gesture (including horizontal wheel and precision touchpad) **pending**, never passed. Keep [M5.4](../docs/roadmaps/terminal-surface.md#milestones) unchecked until builds, headless suites, desktop regression and attended checks pass.

### Attended Pi check

Pi is not a build or automated test dependency. With Pi on PATH (tested with 1.12.0), maximize the Playground, choose **Local shell** and run this from the checkout root:

```powershell
pwsh -NoProfile -File .\tests\smoke\TerminalPi.ps1
```

The [fixture](smoke/TerminalPi.ps1) starts unmodified Pi offline with a temporary agent directory and a synthetic session containing a PNG tool result. Leave image detection on automatic. No login or model request is needed; a missing-model warning is harmless. Check for a single solid red rectangle between `M58BEFORE` and `M58AFTER`. Resize the window and check again for missing or duplicate images and stray protocol text. Press **Ctrl+D** at the empty Pi prompt to exit and let the script remove its temporary files.

### Attended selection checks

**Separate opt-in, human-operated.** After the automated run exits, launch `& $exe` yourself. Use real devices, existing display scales and non-sensitive fixtures. Do not inject input, change Windows preferences, save screenshots or record terminal text.

1. **Read-only history.** Choose **Selection** after sizing the window.
   - Double-click `soft` at the right margin or `wrap` on the next row. Expect **Selection: yes** and one `softwrap` in **Inspect**. Triple-click for the whole `start … softwrap end` line, not the next numbered row.
   - Drag both ways. Double-click and drag to extend by whole words; triple-click and drag to extend by whole logical lines, including wrapped rows.
   - Alt-drag just `alpha` across three rows in all four diagonal directions. Expect three separate `alpha` lines. With both linear and Alt-rectangular drags, select either half of `界`. Check that the highlight and inspected text keep `界`, `é` and `😀` intact. **Clear selection** removes the highlight and disables **Inspect**.
2. **Wheel and precision touchpad.** From the middle of history try detents, slow fractional movement and immediate reversals. Check the current Windows lines/page/disabled setting, synchronized rows and thumb, clamping at both limits and no focus theft when hovering. Compare with the wheel during a drag.
3. **Windowed drag.** Start in the middle of history with room to scroll both ways. Drag just inside the top and bottom edges of the terminal, then farther outside each edge. Expect a usable starting speed, smooth acceleration and a cap. Return to the interior with the button held; the offset must stop immediately. Repeat, releasing at the edge. Check that reaching either scroll limit also stops movement.
4. **Physical monitor edges.** Choose **Full screen** on a display with no neighbor above or below. The controls move to the side. Adjust **Font size (DIP)** and note the `px below grid` value shown in the side panel: `0` for an exact fit, then any positive value for a partial row. For each fit, scroll to the middle and drag from a cell to the very top and bottom monitor pixels without overshooting. Confirm steady selection extension, moving row numbers and offset. Repeat the re-entry and release stops at each edge. Choose **Windowed** to return.
5. **Fractional and mixed DPI.** Use two displays with different Windows **Scale** percentages (one at 125% or 150%), not just different resolutions. With **Selection** open, move the window to the other display and back. Immediately after each move, check cell hit testing and compare autoscroll at equal distances in DIPs outside the panel on the **same mounted view**. Repeat both fullscreen fits on each display. Only after the round trip, reopen **Selection** if needed to split `softwrap` at a new width. Record unavailable displays, fits or devices as pending, not passed.
6. **Exited view.** Open **TUI probe**, wait for `READY`, type `q` and wait for `Ended` / `Exited 23`. Wheel through history, select and clear. Expect selection status and highlight changes but no **Inspect** action. Do not use an interactive shell for inspection.

Record the commit, native architecture, build and suite outcomes, devices, scales, fit remainders and observed edge/stop behavior. Tune only the native band and interval constants in [`Pointer.cpp`](../src/Porchlight.Terminal/Pointer.cpp) from attended feedback. Rebuild and repeat headless, desktop and attended checks after changes. Record the live mixed-DPI round trip separately for [M7 qualification](../docs/roadmaps/terminal-surface.md#milestones). Headless scale checks do not cover moving between displays.

## Desktop smoke tests

[Build Debug](../build-and-run.md#run-a-development-build) and set `$app` to the target `Porchlight.exe` under `bin\ARM64\Debug` or `bin\x64\Debug`. Run [MachineSpaces.ps1](smoke/MachineSpaces.ps1) on an unlocked, unobscured interactive Windows 11 desktop (with title-bar customization support, the target [.NET and Windows App runtimes](../build-and-run.md), and installed `Cascadia Code`, `Consolas`, and `Segoe MDL2 Assets` fonts; the native-caption fallback is not covered) while leaving the mouse and keyboard idle:

```powershell
.\tests\smoke\MachineSpaces.ps1 -Exe $app                                                # all standard suites
.\tests\smoke\MachineSpaces.ps1 -Exe $app -Suite TabClose,ShellExit,Spaces -CheckFocus   # targeted suites + focus
```

- **Flags:** Add `-CheckFocus` to include `SettingsFocus` under `-Suite Settings` and run keyboard-focus assertions (keep the fixture in the foreground). Add `-Startup Browse` or `-Startup Select` to test alternate launch modes in suites that do not pin their own startup mode.
- **Auto-skipping OS probes:** OS gates skip specific pixel assertions while other selected checks continue. High Contrast skips absolute color probes in `SettingsColors`, `SettingsPersistence`, `Sidebar`, `SpaceRows`, and `SettingsLayout` (relative-contrast scrollbar checks in `SettingsLayout` and `SettingsTypography` still require unoccluded scrollbars); disabled Transparency Effects or missing Windows 11 Mica skip backdrop contrast probes; disabled Windows animations skip transient label pixel probes in `SpaceRows`; single-DPI or non-negative-origin fresh launches report unavailable multi-monitor launch coverage at summary (moving an open window does not test launch on another display).

Notification checks use fixture-owned settings and either `--no-notifications` or `--notification-log` for **all** playback, including Settings previews. The harness checks that HKCU notification registration is unchanged. `SettingsNotifications` checks saved startup rules, live withdrawals, attention and read marks, and recorded sound names; use the [manual checks](#windows-notification-activation-and-sounds) for real audio and toast activation.

### Suite selection

Omit `-Suite` when changing startup, window lifecycle, or shared fixture code. Standard suites run by default; opt-in suites require explicit selection or a dedicated build.

| Area changed | Pass to `MachineSpaces.ps1` | Notes |
| --- | --- | --- |
| Window chrome, title bar, or sidebar layout | `-Suite Sidebar,SpaceRows` | Standard. Add `-Suite SidebarPixels` (or `-CheckSidebarPixels`) when changing sidebar animation or resize-repaint staging; requires Windows animations on, a VSync display (`VREFRESH > 1`), and keeping both successive windows visible on the same monitor. |
| Spaces, tabs, creation, or exit handoffs | `-Suite Spaces,TabClose,ShellExit` | Standard. Add `-CheckFocus` for focus handoff checks. |
| Warm tab switching or terminal grid/resize | `-Suite WarmSwitch,TerminalResize` | Standard (`-Verbose` logs physical bounds and DPI). |
| Window shortcuts | `-Suite Shortcuts` | **Opt-in, real desktop input.** Use a foreground, unlocked US keyboard desktop with Caps Lock off. Leave the keyboard and mouse idle. To also verify shortcuts with a tooltip open, add `-CheckShortcutHover` and hover the sidebar toggle by hand when prompted. Also run `-Suite ViewerLifetime` for renderer retirement. |
| Viewer or preview renderer lifetime | `-Suite ViewerLifetime,ViewerRecovery,PreviewLifetime` | Opt-in. `ViewerLifetime` requires per-process GPU memory counters and foreground focus even without `-CheckFocus`. Each batch adds 30 warm switches and 8 hidden Root evictions with reattachment. Use `-ViewerLifetimeBatches 8` (default `2`, up to `30`) for a 64-eviction soak. |
| Backstage pickers, overlay card, or `--select` | `-Suite Backstage` | Standard. |
| Agent roster, seen state, cards, or toasts | `-Suite Agents,AgentNotices,BackgroundNotifications,SettingsNotifications` | Standard. |
| Settings window, themes, fonts, cursor, or TOML persistence | `-Suite Settings` | Standard umbrella for `SettingsPlacement`, `SettingsLayout`, `SettingsColors`, `SettingsCursor`, `SettingsTypography`, `SettingsPersistence`, `SettingsNotifications`, and `SettingsShortcuts` (plus `SettingsFocus` with `-CheckFocus`). For Settings window or page lifetime changes, also run the opt-in `-Suite PreviewLifetime` to verify closed windows and pages are collectible. |
| Font shaping, ligatures, or variable axes | `-Suite FontRendering` | Opt-in. Requires variable `Cascadia Code` installed and an unobscured specimen. |
| Space-switch tab layout latency | `-MeasureSwitchTabs 12` | Opt-in benchmark (`1..96`); run separately from `-Suite` and `-CheckSidebarPixels`. |

**Shortcut editor:** `SettingsShortcuts` checks layout, search, ownership, reset and restart with private TOML files. Add `-CheckFocus` for keyboard traversal, local recorder messages and focus return. The opt-in `Shortcuts` suite verifies real modified chords, conflict links, terminal warnings and immediate routing while Settings stays open. Run `PreviewLifetime` to close Settings with the recorder open and check collection.

For attended review, check light, dark and High Contrast on prepared desktops at standard and enlarged text scales. Verify keycap contrast and alignment, focus outlines, editing accent, wrapping and the recorder above and below a row. With a screen reader, listen for the filter count, binding state and collision feedback. Try a non-US layout, dead keys, AltGr and IME composition. Keep pointer checks human-operated.

### Special opt-in desktop suites

**Backend independence (`MultiplexerFixture` build):** Build the real shell without the shipping adapter. Run this suite alone in the foreground. Each launch uses a private step pipe, isolated settings and a notification log path. The suite checks that `--pipe` is rejected before connection or log creation. The test multiplexer resolves `--machine` by display name and `--select` by terminal session ID. The suite checks exact pane and Backstage launches, missing targets, browsing without attaching, remote-only catalogs, independent capabilities, split-pane navigation, terminal I/O, Backstage, creation, closure, attention, shutdown and disconnect during pending requests.

```powershell
$project = './src/Porchlight.App/Porchlight.App.csproj'
dotnet build $project -c MultiplexerFixture
$out = dotnet msbuild $project -nologo -p:Configuration=MultiplexerFixture -getProperty:TargetDir
.\tests\smoke\MachineSpaces.ps1 -Exe (Join-Path $out 'Porchlight.exe') -Suite BackendIndependence
```

**Hyperlinks and multi-view isolation (`HyperlinkFixture` build):** Replaces shell launches with digests and clipboard/OSC 52 writes with a counter at compile time. `Hyperlinks` exercises Mark-mode activation rather than physical `Ctrl+click`, needing no WSL distro. `MultiView` requires a foreground window. It drives native Ctrl+wheel in both directions, cell spacing and scale changes directly. Check [physical wheel routing and mixed DPI](#terminal-zoom-and-mixed-dpi) manually.

```powershell
$project = './src/Porchlight.App/Porchlight.App.csproj'
dotnet build $project -c HyperlinkFixture
$out = dotnet msbuild $project -nologo -p:Configuration=HyperlinkFixture -getProperty:TargetDir
.\tests\smoke\MachineSpaces.ps1 -Exe (Join-Path $out 'Porchlight.exe') -Suite Hyperlinks,MultiView
```

**Live clipboard and OSC 52 (`SettingsSelection`):** Overwrites the Windows clipboard without restoring it. Run only on a **disposable desktop with clipboard history, cloud sync, and VM/remote clipboard sharing disabled**, with console and fixture side by side, and follow the interactive prompts:

```powershell
.\tests\smoke\MachineSpaces.ps1 -Exe $app -Suite SettingsSelection
```

## Manual checks

### Terminal zoom and mixed DPI

`MultiView` calls `ControlInteractivity.MouseWheel` and tracks its step without raising XAML `PointerWheelChanged`. Use a physical mouse for this check; do not inject desktop input.

1. Launch with `--no-settings` and open two terminal tabs. In a shell without mouse reporting, hold `Ctrl` and scroll up one notch. Change **Settings → Terminal → Cursor shape**, then switch tabs and back. Only the original view should stay enlarged. `Ctrl`+scroll down one notch should restore its original size.
2. With two displays at different Windows scales, move the window to the other display and back. Check that the physical cell size reported by `CSI 16 t` follows the display scale and returns to its original value. Repeat with a Backstage card open and check the warm tab after revealing it.

### Notice pointer release

On a disposable fixture with `--no-settings` and `--no-notifications`, hold down **×** on a notice. Drag outside the button without releasing, let a new notice for the same terminal session arrive, then drag back and release. The original card should stay in place until release and the replacement should remain visible afterward. Repeat with the main window initially inactive. UI Automation Invoke does not exercise pointer capture.

### Windows notification activation and sounds

1. Launch Porchlight normally with notifications enabled and a non-sensitive test agent. Maximize, then minimize the window, let an unwatched agent request input, and click the Windows toast: the window should restore maximized with terminal focus. Repeat with the maximized window behind another app. Dismiss a third toast in Windows and confirm its workspace card remains; with the main window visible but unfocused, click the card directly and confirm it opens that card’s terminal. With a screen reader, confirm only new foreground cards are announced and returning from background does not repeat alerts.
2. With notification audio on and Do Not Disturb off, check `mmsys.cpl` → **Sounds** for **Calendar Reminder** (`Notification.Reminder`) and **Notification** (`Notification.Default`). While viewing another terminal, trigger an input request then a completed turn in separate updates: verify Calendar Reminder then Notification play on **System Sounds** in Volume Mixer (and trigger Sound Sentry if enabled). Repeat while minimized (only Windows toasts play sounds; returning is silent). In **Settings → Notifications**, try each sound and ▶. IM and SMS can sound alike. Set a row to **None** and verify both routes are silent for that kind while its card, screen-reader announcement and Windows toast still work.
3. Minimize the main window behind Settings. Turn off one kind with both kinds in Notification Center; only its notifications should vanish. Turn off **Agent notifications** to clear the rest. Re-enable it and check that only new events appear. Restore your preferences.

### Backstage keyboard passthrough and Settings pointer click

- Open a shell with word movement inside the Backstage card (picker closed) and confirm `Alt+Left` moves by word in the shell rather than navigating, and `Escape` goes to the shell.
- Type in a workspace pane, click **Settings** with a mouse, close it, and type again without clicking: the first key must reach that pane. Focus the sidebar toggle, click **Settings**, close it, and confirm `Space` toggles the sidebar rather than typing into the terminal (automated UIA `Invoke` does not exercise WinUI pointer focus).

### Backstage decks and Spaces header pointer interactions

For attended hover checks, run `-Suite Spaces -CheckMachineHover` with the console visible beside the fixture. Follow the prompts within 10 seconds each: hover the machine name, its Backstage deck when prompted, the far-right action, then the terminal area, without clicking. The harness checks the reveal and status swap, including High Contrast hover outlines when enabled. Repeat with a Windows contrast theme. The unattended `-CheckFocus` checks exercise keyboard reveal and focus outlines without moving the pointer.

Run `-Suite Agents -CheckAgentHover` for the selected agent. Hover the **remote sibling** title, its deck, then the terminal area as prompted. The deck should show the highlighted row through the face and the 2-DIP gap. Hovering the row alone should not activate the deck. Hovering the deck should show the accent and, when animations are enabled, fan the rear window.

On a disposable catalog with machine-only sessions and an agent with live children, check the machine, selected space and agent decks with one, two and three digits:

1. Move rapidly between the row and deck, then open the picker, move into search and dismiss. Only the targeted deck should fan out. The front number, surrounding content and row highlight must not move, and no button rectangle should appear. Repeat with Tab, Space and Escape; check visible focus and a single scope/count announcement.
2. Inspect the overlapping edges and numerals at 100%, 125%, 150% and 200% display scale, including the maximized tab strip. Check Light, Dark, High Contrast and increased Windows text size for clipping. With animations disabled, verify immediate color feedback without movement.

### Backstage picker layout

Run the isolated Backstage and BackendIndependence suites on a display at 200% and at a fractional scale (125% or 150%). The picker probes need unobscured rows. Repeat with larger Windows text and in Light, Dark and a contrast theme. Record unavailable configurations separately.

- Open from a space, a machine, an agent and the card switcher. With no card, move from a parent to its child: the only fill follows the pointer and Enter opens the child. Reopen: the child alone has a leading bar, the parent alone has the fill. Target the child to see both cues together. Check both search edges, family connectors and the pressed and keyboard focus outlines. With a screen reader, distinguish the selected target from “Open in card”.
- Park the pointer on the child, arrow to the parent and scroll, filter, resize or refresh the list. Only actual pointer movement should retarget. Leave the list and press Enter to open the last target. Repeat with the pointer still over the child and click it: the child opens instead. Both actions dismiss the picker; Escape leaves the card alone.
- Scroll a deep family slowly past a row boundary, then filter out its parent. Look for jumps, stray elbows or clipped text. Resize with a later match highlighted: search stays pinned, the match stays visible and the last row fits on opening. Free scrolling can expose partial rows.

### Sidebar scrollbar clearance

Expand enough machines or shorten the window until the sidebar scrolls. Hover the scrollbar and click a chevron and the right edge of a space row—each should activate without grabbing the scrollbar track—then drag the thumb to select the last space. Repeat with Windows **Settings → Accessibility → Visual effects → Always show scrollbars** both off and on, then restore the setting.

### Live OS theme and High Contrast transitions

1. In **Settings → Appearance**, select **System** and **None**. Toggle Windows **Settings → Personalization → Colors → Choose your default app mode** between Light and Dark: both windows should repaint in place (`#F3F3F3` Light / `#202020` Dark) with legible Settings caption glyphs, and reopening Settings should match the current polarity without flashing.
2. Test returning to **System** from forced **Dark** (in Windows Light mode) and forced **Light** (in Windows Dark mode) across **Mica**, **Mica Alt**, **Acrylic**, and **None**. Verify double-click maximize/restore, title-bar drag, right-click system menu, Snap Layouts on Maximize hover, and tab clicks across mixed-DPI monitors when available.
3. With a branded agent such as Claude Code running, leave the Agents roster, its tab and a Backstage card visible. Switch between Dark and Light. Check that icons repaint without losing focus and that hovering the agent and notice icons shows the program name. With a screen reader, check that the notice announces the program once, even when the title matches it.
4. Enable a Windows High Contrast theme (**Settings → Accessibility → Contrast themes**): confirm both windows use `COLOR_WINDOW` with legible caption glyphs, recover when High Contrast turns off, and pass `-Suite SettingsColors,SettingsPersistence,Sidebar,SpaceRows,SettingsLayout,Spaces`. The Spaces suite checks the tab glyph against native foreground colors in High Contrast. Verify that brand tints yield to the selected tab, button hover and pressed colors, including in the Backstage picker, and return when you turn High Contrast off. Restore your Windows settings.

## Real-core checks

Build the target (`Debug` by default; pass `-Platform ARM64|x64` or `-Configuration Release` to override) before running either opt-in script.

**Attach, resize, and survival ([RealAttach.ps1](smoke/RealAttach.ps1)):** Requires Python 3.7+ (`python.exe` on `PATH`) and a disposable local `herdr-core` instance with no unrelated live Porchlight tabs (Porchlight saves the fixture’s space in the `porchlight` document, exiting the tab can otherwise hand off to a neighboring space, and the run uses your live `settings.toml` plus optional `-WindowsTerminalSettings`). Leave both successive windows alone; if interrupted, the `pl-smoke-*` process expires after three minutes—verify the printed name, label, and original core before removing a leftover finished record:

```powershell
if (!$env:HC_TERMINAL_SOCKET) { throw 'Pass the exact local Windows core pipe to -Pipe.' }
pwsh -NoProfile -File .\tests\smoke\RealAttach.ps1 -Pipe $env:HC_TERMINAL_SOCKET
```

**Cold start ([RealColdStart.ps1](smoke/RealColdStart.ps1)):** Starts an installed local `herdr-core` inside an isolated scratch `HC_SESSION` / `XDG_*` environment, verifies Porchlight transitions through `"Starting herdr-core…"` to `"<Windows hostname>, connected"` with the original casing, confirms the daemon survives window close, and stops only that verified scratch daemon on cleanup (retaining `%TEMP%\porchlight-coldstart-*` if teardown is uncertain):

```powershell
pwsh -NoProfile -File .\tests\smoke\RealColdStart.ps1
# Also compare CSI 16 t to rendered cells before and after a font edit, and verify OSC 11 and DEC 2031 (requires python.exe):
pwsh -NoProfile -File .\tests\smoke\RealColdStart.ps1 -CheckDisplay
```
