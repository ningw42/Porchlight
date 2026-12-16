# Porchlight for Windows

Porchlight is a Windows desktop client for HerdR terminals. Pick a machine and space in the sidebar, then a terminal tab to see its screen and type into it. Hover over a machine header and click **+** to create a space with its first shell, or click **+** after the last tab to open another shell in the selected space.

Porchlight saves spaces and tab order separately on each machine. The first live tab’s Git checkout or working folder names the space. To add a standalone tab from the command line, use `hc run --no-parent --label porchlight.space=<id>`. The `--no-parent` flag matters inside another HerdR terminal: without it, the new terminal belongs to that terminal’s tree, even with a space label. Porchlight ignores trees rooted outside its spaces.

**Backstage** keeps child shells, commands, and sub-agents out of the tab strip. Open the stack beside the tabs to search the space’s children by title, address, program, folder, or ancestor. Select one to type into it over your current workspace. For a child running on another machine, the card shows where your input goes. Click **×** or the dimmed area to return without stopping the child. With the picker closed, **Escape** and **Alt+Left** go to the terminal.

Children that outlive their tab appear under **Closed Terminals**. If the space closes, hover over or focus its machine header to find the stack there. Launching with `--select=<address>` opens the exact tab or Backstage card.

Choose **Agents** to see reporting tabs across machines, with those waiting for input or review first. Select a row to visit its tab, or hover over or focus the row and open its stack to inspect children without switching spaces. Only tabs receive notifications and track read status. Opening a picker keeps the current tab in view; a turn that finishes behind a Backstage card stays unread until you return. Porchlight doesn’t import layouts or share read status with HerdR’s desktop app.

When an agent in another terminal needs input or finishes, a card appears over the workspace, even when the sidebar is hidden or you’re using another app. Click the card to open that terminal, or dismiss it with **×** to keep the turn unread. While you’re using Porchlight, new cards chime once per update, with input requests taking priority. The terminal you’re viewing stays quiet.

While you’re away, Windows handles notifications and their sounds, including for the terminal already on screen. Windows respects Do Not Disturb and your notification sound settings. Click a Windows notification to return to its terminal. Windows shows the app, status, machine, and space—not the terminal title.

Both cards and Windows notifications use **Calendar Reminder** for input requests and **Notification** for completed turns. To change or silence either sound system-wide, open `mmsys.cpl` → **Sounds** and choose a sound or **(None)** for that event.

Returning to Porchlight clears its Windows notifications without replaying sounds and leaves the cards in place. Settings counts as part of Porchlight unless the main window is minimized. A turn that finishes behind Settings stays unread until you return to its pane in the main window.

Porchlight attaches to each workspace tab the first time you visit it. Switching back restores the same scroll position, selection, and rendered images without replaying history. Each visited tab uses graphics memory until its terminal or connection ends or you close the window. Backstage keeps only the current card’s terminal view.

Switching tabs or closing the window leaves programs running. **Closing a tab is different:** its × asks the owning HerdR core to end that terminal. When the selected program ends, whether you click × or type `exit`, Porchlight opens the tab to its right, or the one to its left if it was last in the strip. Losing the connection or a background tab ending won’t switch you to another terminal.

When the selected space disappears because all its tabs have ended, Porchlight opens the nearest space with live terminals **below it on the same machine**, then looks above if needed. It opens the tab you last used there in this window, or the first live tab. If no space on that machine has live terminals, or a recovering terminal keeps the current space open, the pane stays empty and shows the exit reason when available.

## Getting started

You need a Windows ARM64 or x64 desktop and an installed HerdR core (`herdr-core` / `hc`) owned by your Windows user. If no local core is listening on the discovered pipe at launch, Porchlight starts it automatically in the background. Follow [Build and launch](build-and-run.md) to install a native Release build in your Start menu, build for either architecture, run a separate Debug build, or import your Windows Terminal appearance.

## Architecture

- [Porchlight.App](src/Porchlight.App) is the WinUI 3 window. The workspace stays attached and resizes behind the Backstage card, but only the front terminal takes input. Closing doesn’t wait for a layout save.
- Porchlight currently uses Windows Terminal’s `TermControl` (via `XamlToolkit.WinUI.Terminal`) for terminal emulation and rendering in both terminal views and the Settings preview.
- [Porchlight.Core](src/Porchlight.Core) resolves the local HerdR gateway, automatically starts a local `herdr-core` daemon when none is listening on the discovered pipe, and shares one gateway connection between the catalog, visited workspace tabs, and Backstage card. It saves tab order and agent read status separately on each core.
- HerdR owns the background daemon and shells and relays connections to its configured remote machines. Porchlight doesn’t open SSH sessions, and explicit `--pipe` targets never auto-start a core.

## Credits

- [XamlToolkit.WinUI.Terminal](https://github.com/lgztx96/XamlToolkit.WinUI.Terminal/tree/0.3.0-alpha/TerminalSample.DotNet) — native control and sample-derived host settings ([MIT notice](src/Porchlight.App/Upstream-LICENSE.txt)).
- [Catppuccin Palette v1.8.0](https://github.com/catppuccin/palette/tree/v1.8.0) — terminal palettes ([MIT license](src/Porchlight.Core/Configuration/Catppuccin/LICENSE.txt)).
- [HerdR’s default program table](https://github.com/herdrdev/herdr-app/blob/v0.1.18/defaults/programs.json) — program names and aliases ([Apache-2.0 license](src/Porchlight.Core/Herdr-LICENSE.txt)).
