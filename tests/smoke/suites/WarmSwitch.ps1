using namespace System.Windows.Automation

. "$PSScriptRoot/../fixture/SettingsWindow.ps1"
. "$PSScriptRoot/../fixture/TerminalProbes.ps1"
. "$PSScriptRoot/../fixture/ToggleSidebarWithPane.ps1"
. "$PSScriptRoot/../fixture/ScreenPixels.ps1"
EnsureScreenPixelHelpers

function PaintHistory($route, $color, [switch]$Alternate) {
    # Red primary history, including behind the TUI. Credit each block before sending the next.
    $block = ("`e[48;2;255;0;0mHistory $route`e[K`r`n" * 200)
    foreach ($i in 1..10) { CursorProbe $route $block '' "history block $i" }
    $enter = if ($Alternate) { "`e[?1049h" }
    CursorProbe $route "$enter`e[?25l`e[48;2;${color}m`e[2J`e[HFixture $route`e[m`e[5n" "`e[0n" 'settled screen'
    $text = WaitForTerminalText PaneHost $root "Fixture $route"
    $panes[$route] = $text.DocumentRange.GetEnclosingElement()
}

function WarmSwitch($pattern, $route, $label, $from, $to) {
    $bounds = (FindId PaneHost).Current.BoundingRectangle
    $sample = [PorchlightSmoke.ScreenPixels]::WatchSwitch($hwnd, ($bounds.Left + $bounds.Right)/2, ($bounds.Top + $bounds.Bottom)/2, $from, $to)
    $pattern.Select()
    $count = $sample.GetAwaiter().GetResult()
    Write-Verbose "$route warm switch: $count owned samples"
    CheckTerminalFocus $route
    if (!(PaneMatches $route $label)) { throw "Wrong warm pane for $route" }
    $text = WaitForTerminalText PaneHost $root "Fixture $route"
    if (!$panes[$route].Equals($text.DocumentRange.GetEnclosingElement())) { throw "Replaced native control for $route" }
    foreach ($view in $state.roots.Values) {
        if ([bool]$view.focusedAddress -ne ($view.activeAddress -ceq $route)) { throw "Incorrect FOCUS for $($view.activeAddress)" }
    }
}

$Startup = 'Default'
Invoke-SmokeFixture -BeforeConnect {
    ActivateFixtureWindow
    $state.automaticInput = $true
} -Test {
    $panes = @{}
    PaintHistory t74 '0;255;0'
    CommitTerminal $localWork t76
    PaintHistory t76 '0;0;255' -Alternate
    $green = 0x00ff00; $blue = 0x0000ff; $yellow = 0xffff00
    foreach ($i in 1..3) {
        WarmSwitch (Pattern TerminalTab-tab/core-local/t74 ([SelectionItemPattern]::Pattern)) t74 $localWork.t74 $blue $green
        WarmSwitch (Pattern TerminalTab-tab/core-local/t76 ([SelectionItemPattern]::Pattern)) t76 $localWork.t76 $green $blue
    }
    SelectSpace core-studio Work $remoteWork core-studio/t74
    PaintHistory core-studio/t74 '255;255;0'
    CursorProbe t74 "`e[5n" "`e[0n" 'automatic reply from a hidden terminal view'
    foreach ($i in 1..3) {
        WarmSwitch (SpacePattern core-local Work) t76 $localWork.t76 $yellow $blue
        WarmSwitch (SpacePattern core-studio Work) core-studio/t74 $remoteWork['core-studio/t74'] $blue $yellow
    }
    SelectSpace core-local Work $localWork t76
    CommitTerminal $localWork t74
    $primary = $panes.t74.GetCurrentPattern([TextPattern]::Pattern)
    $primary.DocumentRange.FindText('Fixture t74', $false, $false).Select()
    $selection = $primary.GetSelection()[0].GetText(-1)
    if (!$selection.StartsWith('Fixture t74')) { throw 'Could not select the fixture text' }
    CommitTerminal $localWork t76
    CommitTerminal $localWork t74
    if ($primary.GetSelection()[0].GetText(-1) -cne $selection) { throw 'Warm reveal cleared the text selection' }
    $scroll = (TerminalScrollBar $panes.t74).GetCurrentPattern([RangeValuePattern]::Pattern)
    if ($scroll.Current.Maximum -lt 1900) { throw 'Primary scrollback was lost' }
    $scroll.SetValue(900)
    [void](WaitFor 'historical reading position' { $scroll.Current.Value -eq 900 })
    CommitTerminal $localWork t76
    CommitTerminal $localWork t74
    if ($scroll.Current.Value -ne 900) { throw 'Warm reveal reset the viewport' }

    $background = $state.roots.t76; $before = $background.resizeCount
    ToggleSidebarWithPane
    $current = $state.roots.t74; $resizes = $current.resizeCount
    ResizeFixtureInDips 900 540
    [void](WaitFor 'visible terminal resize' { $current.resizeCount -gt $resizes })
    if ($background.resizeCount -ne $before) { throw 'Hidden terminal view resized off-screen' }
    CommitTerminal $localWork t76
    [void](WaitFor 'one settled grid on reveal' {
        $background.resizeCount -eq $before + 1 -and $background.columns -eq $current.columns -and $background.rows -eq $current.rows
    })
}
