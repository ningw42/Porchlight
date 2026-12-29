# Invariants

## Shell boundary

- Keep shell policy independent of WinUI, WinRT, synchronization contexts and backend protocols. Use only the [multiplexer contract](../Porchlight.Multiplexer/AGENTS.md) for backend interaction.
- Give each [window operation](../../docs/adr/0003-window-operations.md) one implementation across input methods. Recheck availability at invocation. Apply navigation once, before dismissing Backstage, so the outgoing pane stays covered.
- Preserve modifier sides until AltGr filtering. Pass typing, AltGr and IME input through. Consume matched shortcuts even when the action is unavailable or the repeat is suppressed.

## Navigation and exit

- Never substitute a different target for an exact request. Follow a session’s live placement, not a stale row or title. Browsing selects a scope without attaching.
- Keep selection and recovery window-local. Renew the view even if reconnect overtakes repaint. A replacement machine inherits no selection memory.
- Feedback deadlines never cancel requests. A reconnect reply cannot restore a route, and a lost stream cannot prove exit.
- Automatic whole-tab handoff requires tab removal plus either close acceptance or confirmed exit, in either order. Never let a late refusal mask stream loss.

## Settings and user data

- Persist deliberate edits, never reconstructed effective options. Preserve unrelated TOML, comments and formatting. Replace atomically; fail closed on ambiguous storage paths or unreadable files.
- Resolve links without filesystem I/O. Allow valid HTTP(S) anywhere; allow files only on the local execution machine. Decode strict UTF-8, reject DOS devices on drives and keep paths inside the original drive or named WSL share. Probe existence only when opening.
- Explicit copy supersedes queued program clipboard writes. Keep coalescing local to each pane.

# Current decisions

## Window navigation

- `WindowSelection` folds every cursor revision on the window thread. Stamp replies when queued, apply them after their revision, then evaluate deadlines. Timers and invalidations only wake the fold.
- On disposal, keep the last snapshot but release the cursor and callbacks. Exercise coalesced revisions in [gateway-free tests](../../tests/TESTING.md#unit-and-transport-tests).
- Remember tabs by space and pane sessions by tab within a machine incarnation. Resolve relative moves from the observed order, including collapsed agent groups. A relative no-op preserves launch handoff and Backstage.
- Suspend the destination across route loss. Choosing another destination or a live timeout fallback ends recovery; opening a card does not. After fallback, never redirect input to the old destination.
- Wait only on the pinned launch target. Opening a picker cancels startup selection, not creation handoff. Explicit navigation, including opening a card, disarms creation handoff without freeing the request slot.
- Recheck a created tab in its requested destination before choosing its first pane. Expand the machine only for a new space.
- Track reconnects per machine and closes per tab; replies can arrive without revisions.
- Keep reconnect refusals through unrelated updates and target removal. Restore guidance when the target or selected machine returns or changes health or guidance.

## Exit handoff

- Cancel automatic tab handoff on a new destination, creation, route loss, a move during close, live disownment or stream loss before acceptance. Keep the retiring `TerminalViewToken` for late outcomes.
- When the selected pane disappears, distinguish a surviving split from an eligible whole-tab handoff:

```mermaid
flowchart TD
    Tab{Tab still present?} -->|Yes| Close{Close pending or accepted?}
    Close -->|Yes| Wait[Defer sibling selection]
    Close -->|No| Sibling[Prefer nearest surviving sibling]
    Tab -->|No| Confirmed{Close accepted or exit confirmed?}
    Confirmed -->|No| Hold[Keep the slot and wait]
    Confirmed -->|Yes| Space{Original space?}
    Space -->|Has tabs| Slot[Reuse the vacated slot]
    Space -->|Settling| Hold
    Space -->|Settled empty| Stay[Stay in the empty space]
    Space -->|Pruned| Other[Prefer occupied spaces below then above on this machine]
```

## Backstage

- Project families before filtering, depth-first in adapter order. Group only space results with an unfiltered pane origin: selected pane first, then tab order, then orphans.
- A card’s switcher falls back from agent → space → machine in place. An already open switcher keeps its scope when an agent stops reporting. Revalidate both the displayed source and the live choice before switching.

## Notifications

- In `NotificationCenter`, watch the active main window’s uncovered ready pane before draining. Settings can keep the app foreground without watching unless the main window is minimized. Allow one turn for activation handoff.
- While settings load, fold revisions without draining. On return, silence only uninterrupted background attention. Apply retractions before revealing hidden notices. Mirror background arrivals even for the viewed pane.
- Serialize batches, edits and clicks across re-entry. Chime once per new foreground batch, preferring audible input requests to completions. Never chime for reveals or activation backlog. Dismiss by instance and activate by live session placement.

## Settings and terminal output

- Resolve each field: defaults → saved settings → [CLI](../../build-and-run.md#terminal-appearance-and-settings) → in-window edits. Keep imported colors distinct from like-named built-ins.
- Isolate decode failures per section. Recover syntax errors only in losslessly isolated notification or shortcut tables with a valid remainder.
- Sparse shortcuts inherit on omission or empty text; `none` unbinds. File overrides can shadow untouched defaults, not each other. Interactive edits cannot take an effective chord.
- For `TermControl`, decode UTF-8 per view before injecting blink changes at safe VT boundaries. Flush partial scalars only on confirmed exit. Later program choices win.
- During reload, coalesce physical cell measurements per view. Publish changed display facts before blink, retaining old colors if reload fails. Reapply only explicit blink preferences on scheme changes.

## Program icons

- Match canonical IDs before aliases, unique ignoring case. Group shell executables under `shell`. Leave codepoints to the generated assets.
- Pair dark and light tints with ≥4.5:1 contrast on `#2C2C2C` and `#F3F3F3` respectively, or inherit both. Follow [Updating program icons](ProgramIcons/README.md) for artwork and catalog changes.
