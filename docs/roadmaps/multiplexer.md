# Multiplexer Migration

[Porchlight’s WinUI shell](../../README.md#architecture) now uses the [multiplexer](../../GLOSSARY.md#language) contract defined in [ADR-0002](../adr/0002-multiplexer.md). All eight milestones are complete. The shipping build uses `herdr-core`; the `MultiplexerFixture` build drives the same navigation, terminal views, and notifications with a test adapter.

## Strategy

- **Sketch the whole interface before migrating the first interaction:** At the start of milestone 1, draft the multiplexer interface from how the shell uses `herdr-core` today. Describe user actions and observable outcomes rather than mirroring `CoreSession`. Treat the draft as a starting point, not a frozen contract. Revise it as each milestone tests those assumptions.
- **Migrate one interaction at a time:** Add each part of the contract with its plain .NET adapter implementation, WinUI caller, and tests. Reuse the existing connection and catalog, removing each direct call as its replacement lands. Do not introduce a second source of truth or a fallback path.
- **Test both sides of the seam:** Keep fake gateways for `herdr-core` protocol tests. Drive shell tests directly through the contract with unrelated tab and session IDs, server-ordered layouts, Backstage without lineage, and missing capabilities.
- **Defer concrete design to milestone specs:** Project splits, type signatures, threading details, and individual test cases belong in per-milestone specifications and GitHub issues.

## Milestones

**Every milestone must ship a working Porchlight app.** Check a box only after the app builds, launches, and supports both the migrated interaction and existing `herdr-core` workflows. Run the [relevant tests](../../tests/TESTING.md) and fix regressions before moving on.

- [x] **1. Read-only contract and live browsing** — Define opaque IDs, immutable snapshots, change notifications, and capabilities. Project today’s `herdr-core` layout as one pane per tab. Verify that each `--browse` refresh renders machines, spaces, tabs, Backstage, and Agents from the same snapshot without attaching.
- [x] **2. Startup and navigation** — Select one adapter per window. Let it handle discovery, cold start, and `--machine` and `--select` resolution. Keep space, tab, and focus choices local to each window. Verify that renames preserve selection, reconnects restore it unless the user navigated away, and a missing exact target never redirects input.
- [x] **3. Terminal attachments** — Connect the current terminal view to an attachment handle. Deliver VT output in order, separate user input from automatic replies, and forward resize and focus changes. Verify warm tab switches without replay, window close without ending sessions, and distinct outcomes for detach, confirmed exit, and disconnect.
- [x] **4. Backstage across machines** — Use the same attachment interface for one transient card. Let the adapter project optional lineage and route to the execution machine even when it differs from the space’s owner. Verify that an exited card retains final output and blocks input to the covered pane until dismissed.
- [x] **5. New tabs and spaces** — Gate creation on capabilities. Request a new tab in an existing space or a new space with its first tab. Adapters must publish the confirmed placement in `CurrentSnapshot` and signal `SnapshotChanged` before completing the request with `CreateResult.Created`. Verify that the shell waits for this confirmation and selects the tab only if it is still in the requested destination. Navigating away cancels automatic selection, not the launch.
- [x] **6. Tab close and exit** — Request closure by tab ID without selecting a background tab. For the selected tab, verify that `herdr-core` handoff requires two signals in either order: removal from the layout and confirmation of either close acceptance or session exit. Attachment loss alone is not an exit.
- [x] **7. Agent attention and notifications** — Send watch signals only for the ready, uncovered pane in the active window. Let the adapter track read status and report attention changes. Keep notification rules and delivery in the shell. Verify that reconnects do not replay alerts and stale toast clicks cannot target another session.
- [x] **8. Backend independence and parity** — Drive the shell with a test adapter that needs no gateway. Verify that only startup code selects a concrete adapter and that the shell gates optional actions on capabilities, not backend identity. Pass the [unit, desktop, and real-core checks](../../tests/TESTING.md) with the `herdr-core` adapter and update the architecture overview.

## Guardrails and Open Questions

- **Tab identity is not session identity:** In milestone 1, test a snapshot with a binary split. Each pane is keyed by its session, which can occupy at most one pane. Removing one pane leaves its sibling in the same tab; removing the last closes the tab but can leave an empty space. Split editing and parking live sessions are separate features, not prerequisites for migration.
- **Diagnostics:** Keep disconnect messages, offline guidance, and layout warnings adapter-authored. Never forward raw backend errors or terminal output to status messages, notifications, or logs.
- **Independent terminal migration:** Only the shell connects attachments to views. Neither this migration nor the [Terminal Surface roadmap](terminal-surface.md) needs to wait for the other.
- **Second backend:** [#260](https://github.com/ningw42/Porchlight/issues/260#issuecomment-8148089920) verified Rex’s snapshot followed by live VT. Resolve [snapshot delivery through the attachment](../adr/0002-multiplexer.md) and qualify [first presentation](terminal-surface.md#guardrails-and-open-questions) before shipping interactive Rex support.
