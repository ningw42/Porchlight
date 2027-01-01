# Porchlight for Windows

Porchlight is a Windows desktop client for persistent terminal multiplexers. It ships with [`herdr-core`](https://herdr.dev/core/), which keeps terminal sessions running on local and remote machines. Organize your terminals into spaces and tabs per machine, open child commands and sub-agents in **Backstage**, and use **Agents** to see which coding agents need input or have finished a turn.

Switching tabs or closing the window leaves programs running. **Closing a tab is different:** its × asks the owning core to end that terminal.

## Getting started

You need a Windows ARM64 or x64 desktop and `herdr-core` (`hc`) installed. Porchlight starts the local core automatically when needed. Follow [Build and launch](build-and-run.md) to install Porchlight in your Start menu, run a development build, or [choose a local core and terminal](build-and-run.md#choose-a-local-core-and-terminal).

Use [Settings → Shortcuts](build-and-run.md#window-shortcuts) to find, change or unassign main-window shortcuts. Changes take effect on the next press, even with a terminal focused.

Use [Settings → Notifications](build-and-run.md#agent-notifications) to pause agent alerts, keep only input requests or completed turns, or choose a different Windows sound for each. **Agents** still shows what needs your attention.

## Architecture

- [Porchlight.App](src/Porchlight.App) is the WinUI 3 shell. Startup selects one multiplexer per window. The shell renders its catalog, keeps visited pane views warm, and hosts Backstage, Settings, and Windows notifications.
- [Porchlight.Core](src/Porchlight.Core) manages window-local selection, program icons, agent notification rules, terminal stream helpers, and local settings. It has no dependency on a specific backend.
- [Porchlight.Multiplexer](src/Porchlight.Multiplexer) defines the [contract](docs/adr/0002-multiplexer.md): immutable snapshots of machines, spaces, tabs, panes, sessions, Backstage and agents, plus capabilities, operations and attachments.
- [Porchlight.Multiplexer.HerdrCore](src/Porchlight.Multiplexer.HerdrCore) finds or starts the local `herdr-core` daemon, carries catalog updates and terminal streams over one pipe, and stores layouts and agent read status on each core. The local core relays remote connections; Porchlight never opens SSH connections itself.
- The shell connects each attachment to Windows Terminal’s `TermControl` (via `XamlToolkit.WinUI.Terminal`) for emulation and rendering. The Settings preview uses the same control with sample output.

## Credits

- [XamlToolkit.WinUI.Terminal](https://github.com/lgztx96/XamlToolkit.WinUI.Terminal/tree/0.3.0-alpha/TerminalSample.DotNet) — native control and sample-derived host settings ([MIT notice](src/Porchlight.App/Upstream-LICENSE.txt)).
- [Catppuccin Palette v1.8.0](https://github.com/catppuccin/palette/tree/v1.8.0) — terminal palettes ([MIT license](src/Porchlight.Core/Configuration/Catppuccin/LICENSE.txt)).
- [Program icons](src/Porchlight.Core/ProgramIcons) — adapted from Simple Icons, Lucide, LobeHub and individual project marks ([notices and licenses](src/Porchlight.Core/ProgramIcons/ProgramIcons-NOTICES.txt)).
- [Default program table from `herdr-app`](https://github.com/herdrdev/herdr-app/blob/v0.1.18/defaults/programs.json) — program names and aliases ([Apache-2.0 license](src/herdr-app-LICENSE.txt)).
