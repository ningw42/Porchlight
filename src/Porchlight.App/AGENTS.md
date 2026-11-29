# Selection and lifetime

- Remember the selected tab per machine and space for this window only. Catalog updates may refresh tabs but must not switch viewers.
- A create click selects only the shell confirmed by both the launch reply and its catalog placement. An unanswered launch stays pending. After acknowledgment, wait up to 30 seconds for a live placement, then release the controls without retrying or selecting a late tab. Later navigation or disconnect revokes the selection intent.
- Closing the window detaches. Closing a tab targets that terminal, selected or not; remove the tab only when the catalog confirms it is gone.
- Wait for the outgoing attachment and render callbacks to finish before releasing the control on the UI thread. Only the latest selection may mount a replacement.

# Rendering and privacy

- The live pane and Settings preview use separate native controls with one shared appearance snapshot. The preview renders sample text without connecting to a gateway.
- Apply appearance edits in place. Font-only edits preserve program colors; blink changes go to the renderer at a safe VT boundary, never to the program.
- Allow only user-initiated clipboard access. Disable VT-requested clipboard writes and keep terminal input, output, and clipboard contents out of logs.

# Guides

- For native build prerequisites or launch options, see [Build and launch](../../build-and-run.md).
- For pane, Settings, or window changes, see [Desktop smoke tests](../../tests/TESTING.md#desktop-smoke-tests).
