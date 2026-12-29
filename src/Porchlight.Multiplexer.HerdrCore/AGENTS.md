# Invariants

## Adapter boundary

- Export only `HerdrCoreLaunch` and `HerdrCoreMultiplexer`. Keep discovery, protocols and persistence behind the [multiplexer contract](../Porchlight.Multiplexer/AGENTS.md), independent of UI threads.
- Author diagnostics locally. Never surface raw RPC errors, stderr, OS messages or terminal bytes. Derive program identity and allowlist structured status at ingestion; discard command lines and free-form agent reports.
- Fail closed on ambiguous identity. Pin operations to the intended machine and terminal; never follow a reassigned alias or retry an ambiguous launch or kill.

## Ownership and continuity

- A rename preserves placement, lineage, attachments and agent turns. A replacement does not inherit them. Losing a route is neither exit nor proof that saved placement is stale.
- Keep Backstage descendants out of persisted tabs and agent supervision. Preserve their surviving origin separately from the execution route.
- Losing either route initiates silent detach. Losing ownership while both routes are healthy means the session is unavailable.
- Publish placement, agents and capabilities as one revision. Preserve each transition even when a frame contains several. Signal outside locks: observers can re-enter or dispose immediately.

## Stream lifetime

- Bound outstanding output through callback return, including the in-flight frame. Serialize admission with revocation. Discard queued output on detach, but join admitted callbacks.
- A failed exit drain is a stream failure. Losing one relayed stream must not tear down healthy attachments or the catalog.
- Publish disconnection without waiting on output callbacks. Disposal still joins them, startup work and publishers.

# Current decisions

## Discovery and launch

- Cold start requires confirmed absence of a discovered same-user local pipe. Explicit pipes, busy pipes, invalid session or config data (including duplicate keys) and post-connect failures never authorize spawning.
- Probe fully qualified executables. Own the whole `--version` process tree in a kill-on-close job from creation, including late starts.
- Run `connect` outside that job with the original environment and immediate stdin EOF. Abort only the starter so detached daemons survive.
- Inherit only standard handles. Deadlines stop waiting, not ownership: join late helpers and readers on disposal without waiting for inherited stdio on cancellation.
- Subscribe before pulling the baseline. Bind [launch names](../../build-and-run.md#choose-a-local-core-and-terminal) once and publish before replaying buffered events. Wait only on the target’s layouts.
- Use [fake pipes](../../tests/TESTING.md#unit-and-transport-tests) for transport tests. Follow the [real-core checks](../../tests/TESTING.md#real-core-checks) for opt-in startup and attach tests.

## Routing and reconciliation

- Resolve incoming terminal and parent addresses against the confirmed roster. Bare `tN` is local; ID or alias can qualify either end. Startup addresses use bare local IDs or remote aliases. Split a space token at the first slash only.
- Route remote terminal, document and exec calls by ID; omit `on` locally. Validate grants against the requested or current alias for that ID. Remote document events use aliases.
- Only `machine.connect` dials by current alias. Allow one request per eligible ID. Refresh listings on dispatch and reply; only listings change health. If dialing continues, block another attempt through a listing dispatched after the reply.
- Keep one listing in flight. It can confirm only events consumed before dispatch, even if sequence numbers repeat. Credit frames before requesting a follow-up; attachment activity never polls.
- Buffer arrivals whose machine is uncertain. Apply all alias moves before assigning them, especially on swaps. A delayed removal for an old alias must not retire the renamed session.
- Snapshot omission affects one spelling. Confirmed removal or exit ends all spellings of that session, not a later arrival. Sever stale parent links under both alias and ID on reassignment.

## Catalog and documents

- Merge by machine and local terminal ID. Newest full record wins; ties never promote children. Only parentless terminals with saved placement or a `porchlight.space` label become tabs. Malformed non-null parents still denote children.
- Collapse dead or unavailable ancestors to the nearest live parent and finest surviving origin (pane → space → machine). Route the card by execution machine. Use OSC titles only for active agents without a distinct tab name.
- Serialize layout document reads and writes per machine. First saved placement wins. Preserve unknown fields and reject duplicate keys. Never treat a malformed document as empty.
- Block writes after invalid reads, unsupported schemas or non-conflict write failures until a valid read. On conflict, rebase appends and confirmed removals on the winning document.
- Append before pruning. Protect pending launches; retain offline and `holder_lost` entries. Prune dead tabs only on `terminal.get` evidence (`exited`, `killed` or `not_found`). A known child is never a tab.
- Reject UNC folders. Store an empty unknown remote folder, not the client’s home. Run checkout probes as `git -C` arguments through `machine.exec` without a shell or target working directory.

## Creation and closure

- Check shutdown and capability before resolving a destination under the session lock. Pin route, space label, `no_parent: true` and launch colors. Retry a followed folder at home once only on definite spawn failure.
- Keep the launch slot until a snapshot places the new terminal in the requested space and observers have been notified, or confirmation fails. The launch reply alone is insufficient.
- Keep a separate kill slot until reply or disconnect. Never time out or retry a kill.

## Attachment protocol

- Revalidate routes under the session lock. Reserve one lease per placed terminal and one shared Backstage slot. Track changes to a live card’s origin across resyncs.
- Use `automatic_input` only if both hello and attach negotiated it. Send complete `FACTS` retaining known cell pixels: relays replay only the last frame.
- An empty `CLOSE` acknowledges detach only after the client issued it. An unsolicited empty close means stream loss on a granted remote execution channel; reject it on local or unknown channels.
- An offline relay’s detach timeout reports `Disconnected` without ending the catalog. Pending grants and retired leases must not delay pipe shutdown.
- Card retirement frees the shared slot for other sessions. Keep the target and request or channel reserved until refusal, `CLOSE` or teardown.

## Attention and publication

- A restart breaks continuity even with identical reports. Hold working → idle briefly for the matching turn; if it expires during reconciliation, deliver only after confirming continuity.
- Revalidate watches against uncovered live pane leases. Project arrivals from captured records, not a later catalog.
- Coalesce `porchlight.seen` writes. A lower shared watermark means unread; use local history only when shared state is absent.
- Capture under the session lock, including watch retractions without row changes. Flush in capture order even if a later line fails. Publish the timeline and command target together under the adapter lock.
- Suppress commands immediately on disposal. Publish pending live revisions before `Ended`. Keep the bound session available for final retractions after the command target is gone.
