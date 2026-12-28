# Terminal surface

- Keep Ghostty and its callbacks behind the C API. Only VT ingestion produces protocol replies; key and paste encoders return user input to the caller.
- Serialize calls per surface. Stop all callers before destruction and retire a faulted stream rather than replaying partially consumed bytes.
- Keep [headless verification](../../tests/TESTING.md#terminal-foundation) independent of the WinUI and multiplexer builds.
