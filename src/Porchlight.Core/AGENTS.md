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
- Seed each machine’s tab order from its loaded `herdr-app` document. Within saved tabs show ordinary blocks depth first, then floats. Append unplaced labelled terminals at startup and new arrivals at the right edge; `Unassigned` is never a saved space.
- Save new positions immediately, with one versioned document request per machine. On conflict, read the accepted layout and append live terminals still missing from it. Close without waiting for layout writes; reconnect adopts any positions not saved.
- Show readable layout order even if editing is blocked. Append to the shared tab arrays without interpreting or replacing existing tab contents.
- Launch shells through `terminal.run` with [HerdR’s adoption labels](https://github.com/herdrdev/herdr-app/blob/v0.1.18/defaults/AGENTS.md#L143-L155); saving a position must never replay a launch.
- An unnamed [saved space](https://github.com/herdrdev/herdr-app/blob/v0.1.18/src/model.rs#L268-L280) uses its first ordinary pane’s checkout or cwd, then its saved folder. A provisional labelled space is also unnamed: use the first effective member in strip order, not the label ID. Save its live folder or, on Local, the user’s home if no folder is known.
- Show one tab per live terminal using HerdR’s [tab naming](https://github.com/herdrdev/herdr-app/blob/v0.1.18/defaults/mods/tabs/main.js#L14-L28) rules.
- For checkout names, run only the fixed Git lookup on the terminal’s machine. Pass the working directory as an argument without a shell; use the reported folder if lookup is unavailable.
