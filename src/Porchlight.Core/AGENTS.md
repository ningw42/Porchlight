# Gateway and routing

- Open only the selected, same-user local pipe. Route remote aliases through that gateway.
- Pin launch, attach and kill requests to the selected machine’s stable ID. Require the full terminal address to match on attach; never substitute another target.

# Attachment lifetime and I/O

- The gateway session owns the catalog. Each attachment owns its decoder and bounded queue of ordered writes.
- Credit original bytes only after the decoder and renderer accept them, not on pipe read.
- Distinguish detach, transport loss, and confirmed program exit.
- The control cannot identify input origin. Only writes nested in the same attachment’s synchronous output callback qualify as automatic input, and only if both the handshake and attach reply advertise support. Send all other writes as ordinary input.

# Spaces and tabs

- Project the catalog without attaching. Space IDs are machine-local. Saved membership wins over labels; use the first saved placement of each address, preferring machine-local keys over qualified keys.
- Follow published space and tab order. Within each saved tab show ordinary blocks depth first, then its floats. Append unplaced live terminals by address until the owner publishes their positions.
- Launch new shells through `terminal.run` with [HerdR’s adoption labels](https://github.com/herdrdev/herdr-app/blob/v0.1.18/defaults/AGENTS.md#L143-L155). Only the owning app writes its shared layout; `Unassigned` is intentionally unlabelled.
- An unnamed [saved space](https://github.com/herdrdev/herdr-app/blob/v0.1.18/src/model.rs#L268-L280) uses its first ordinary pane’s checkout or cwd, then its saved folder. Before publication, paired `herdr.space`/`herdr.tab` labels on any effective member imply an unnamed space: use the first member by address. A space label alone keeps its literal name.
- Show one tab per live terminal using HerdR’s [tab naming](https://github.com/herdrdev/herdr-app/blob/v0.1.18/defaults/mods/tabs/main.js#L14-L28) rules.
- For checkout names, run only the fixed Git lookup on the terminal’s machine. Pass the working directory as an argument without a shell; use the reported folder if lookup is unavailable.
