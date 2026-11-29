# Gateway and routing

- Open only the selected, same-user local pipe. Route remote aliases through that gateway.
- Pin attach and kill requests to the selected machine’s stable ID. Require the full terminal address to match on attach; never substitute another target.

# Attachment lifetime and I/O

- The gateway session owns the catalog. Each attachment owns its decoder and bounded queue of ordered writes.
- Credit original bytes only after the decoder and renderer accept them, not on pipe read.
- Distinguish detach, transport loss, and confirmed program exit.
- The control cannot identify input origin. Only writes nested in the same attachment’s synchronous output callback qualify as automatic input, and only if both the handshake and attach reply advertise support. Send all other writes as ordinary input.

# Spaces and tabs

- Derive spaces and tabs from metadata without attaching or writing back. Saved placement and order take precedence over labels; space IDs are machine-local, not display names.
- Follow HerdR’s [space naming](https://github.com/herdrdev/herdr-app/blob/v0.1.18/src/model.rs#L268-L280) and [tab naming](https://github.com/herdrdev/herdr-app/blob/v0.1.18/defaults/mods/tabs/main.js#L14-L28) rules, with one tab per live terminal.
- For checkout names, run only the fixed Git lookup on the terminal’s machine. Pass the working directory as an argument without a shell; use the reported folder if lookup is unavailable.
