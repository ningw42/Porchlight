# Porchlight for Windows

Porchlight is a Windows desktop client for [`herdr-core`](https://herdr.dev/core/), which keeps terminal sessions running on local and remote machines. Root terminals live in spaces and tabs per machine, child commands and sub-agents stay out of the tab strip in **Backstage**, and reporting coding agents appear across machines in **Agents** with notifications when they need input or finish a turn.

Switching tabs or closing the window leaves programs running. **Closing a tab is different:** its × asks the owning core to end that terminal.

## Getting started

You need a Windows ARM64 or x64 desktop and `herdr-core` (`hc`) installed. Porchlight starts the local core automatically when needed. Follow [Build and launch](build-and-run.md) to install Porchlight in your Start menu, run a development build, or configure launch options.

Use [Settings → Notifications](build-and-run.md#agent-notifications) to pause agent alerts, keep only input requests or completed turns, or choose a different Windows sound for each. **Agents** still shows what needs your attention.

## Architecture

- [Porchlight.App](src/Porchlight.App) is the WinUI 3 window. It retains a terminal view for each visited workspace tab, hosts a single overlay view for Backstage, and routes agent notifications and Settings.
- Porchlight currently uses Windows Terminal’s `TermControl` (via `XamlToolkit.WinUI.Terminal`) for terminal emulation and rendering in both terminal views and the Settings preview.
- [Porchlight.Core](src/Porchlight.Core) resolves and starts the local `herdr-core` gateway, multiplexes the catalog and terminal attachments over one pipe, stores space layouts and agent read status on each core, and manages local settings.
- `herdr-core` owns terminal sessions and relays connections to its configured remote machines; Porchlight never opens SSH connections itself.

## Credits

- [XamlToolkit.WinUI.Terminal](https://github.com/lgztx96/XamlToolkit.WinUI.Terminal/tree/0.3.0-alpha/TerminalSample.DotNet) — native control and sample-derived host settings ([MIT notice](src/Porchlight.App/Upstream-LICENSE.txt)).
- [Catppuccin Palette v1.8.0](https://github.com/catppuccin/palette/tree/v1.8.0) — terminal palettes ([MIT license](src/Porchlight.Core/Configuration/Catppuccin/LICENSE.txt)).
- [Default program table from `herdr-app`](https://github.com/herdrdev/herdr-app/blob/v0.1.18/defaults/programs.json) — program names and aliases ([Apache-2.0 license](src/Porchlight.Multiplexer.HerdrCore/herdr-app-LICENSE.txt)).
