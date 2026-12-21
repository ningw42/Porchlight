using namespace System.Windows.Automation

. "$PSScriptRoot/../fixture/TerminalProbes.ps1"

function SendKeyToPane([int]$vk) {
    $pane = WaitFor 'mounted TermControl' {
        $hostElement = FindId PaneHost
        if ($hostElement) { $hostElement.FindFirst('Descendants', [PropertyCondition]::new([AutomationElement]::ClassNameProperty, 'TermControl')) }
    }
    $site = WaitFor 'InputSiteWindowClass' {
        $root.FindFirst('Descendants', [PropertyCondition]::new([AutomationElement]::ClassNameProperty, 'InputSiteWindowClass'))
    }
    $child = [IntPtr]$site.Current.NativeWindowHandle
    if ($child -eq [IntPtr]::Zero -or $site.Current.ProcessId -ne $viewer.Id) { throw 'Wrong input site HWND owner' }
    $pane.SetFocus()
    if (![PorchlightChrome]::PostMessage($child, 0x100, [IntPtr]$vk, [IntPtr]1) -or
        ![PorchlightChrome]::PostMessage($child, 0x101, [IntPtr]$vk, [IntPtr]::new([long]0xc0000001))) {
        throw 'Addressed key message failed'
    }
}

function AssertUnchangedGeometry($baseline, $after) {
    CursorProbe $address "`e[18t" "`e[8;$($baseline.rows);$($baseline.columns)t" "to report the original grid after $after"
    $bounds = $root.Current.BoundingRectangle
    if ($bounds -ne $baseline.bounds) { throw "Window bounds changed after ${after}: $($baseline.bounds) -> $bounds" }
    if ($grid.rows -ne $baseline.rows -or $grid.columns -ne $baseline.columns -or $grid.resizeCount -ne $baseline.resizeCount) {
        throw "Gateway grid changed after ${after}: $($baseline.columns)x$($baseline.rows) (resizes=$($baseline.resizeCount)) -> $($grid.columns)x$($grid.rows) (resizes=$($grid.resizeCount))"
    }
}

Invoke-SmokeFixture -Test {
    if (!$state.activeAddress) { CommitTerminal $localWork t74 }
    $address = $state.activeAddress
    $grid = $state.roots[$address]

    # The fixture banner starts in row 1, column 1. Check the rendered cell and the
    # control bounds separately so either terminal padding or an outer inset is caught.
    $text = WaitForTerminalText PaneHost $root "Fixture $address"
    $frame = (FindId TerminalArea).Current.BoundingRectangle
    $pane = $text.DocumentRange.GetEnclosingElement().Current.BoundingRectangle
    $first = $text.DocumentRange.FindText('F', $false, $false).GetBoundingRectangles()
    if ($pane -ne $frame -or $first.Count -ne 1 -or [Math]::Abs($first[0].Left - $frame.Left) -gt 1 -or
        [Math]::Abs($first[0].Top - $frame.Top) -gt 1) {
        throw "Expected a flush terminal and first cell: terminal area $frame, terminal $pane, first cell $first"
    }

    $cell = TerminalCellPixels $text 'Fixture'
    if ($grid.cell -cne $cell -or $grid.factsCount) { throw "Expected $cell on attach, got $($grid.cell) after $($grid.factsCount) FACTS" }

    # Capture immutable baseline once the initial layout settles. FakeGateway strictly rejects
    # any unrequested CLOSE, unauthorized reattach, or other-channel DATA for the rest of the run.
    [void](WaitFor 'initial pane dimensions' { $grid.rows -gt 0 -and $grid.columns -gt 0 })
    $baseline = @{
        bounds = $root.Current.BoundingRectangle
        rows = $grid.rows
        columns = $grid.columns
        resizeCount = $grid.resizeCount
    }
    CursorProbe $address "`e[18t" "`e[8;$($baseline.rows);$($baseline.columns)t" 'to answer baseline size query'

    # Whole XTWINOPS resize request matching crash dumps must not crash or detach the terminal view.
    CursorProbe $address "`e[8;59;248tafter-whole-resize`r`n" '' 'to consume whole XTWINOPS resize request'
    [void](WaitForTerminalText PaneHost $root @('after-whole-resize'))
    AssertUnchangedGeometry $baseline 'whole resize request'

    # Split XTWINOPS resize request across three separate output frames must leave adjacent text intact.
    CursorProbe $address "lead-`e[8;" '' 'to consume first chunk of split resize'
    CursorProbe $address '120;' '' 'to consume middle chunk of split resize'
    CursorProbe $address "200t-tail`r`n" '' 'to consume final chunk of split resize'
    [void](WaitForTerminalText PaneHost $root @('lead--tail'))
    AssertUnchangedGeometry $baseline 'split resize request'

    # DECCOLM enable (?40h) + 132-column switch (?3h) must not crash, while sibling modes (25) still apply.
    CursorProbe $address "`e[?25l`e[?40;25h`e[?3hafter-deccolm`r`n" '' 'to consume DECCOLM sequence'
    [void](WaitForTerminalText PaneHost $root @('after-deccolm'))
    AssertUnchangedGeometry $baseline 'legacy column switch'
    CursorProbe $address "`e[?25`$p" "`e[?25;1`$y" 'to preserve sibling mode 25'

    # Unrelated CSI starting with 8 (CUP row 8, col 1) still executes.
    CursorProbe $address "`e[8;1H`e[6n" "`e[8;1R" 'to execute unrelated CSI starting with 8'

    # Keystrokes still reach the same attached terminal without reconnecting.
    $grid.expectInputByte = [byte][char]'k'
    SendKeyToPane 75 # VK_K -> 'k'
    [void](WaitFor 'keystroke on the same channel after resize requests' { $null -eq $grid.expectInputByte })

    # Resizing the Porchlight window still updates the remote terminal's dimensions and CSI 18t reports them.
    # Grow into the remaining work area without crossing the sidebar collapse threshold on a shrink.
    $geo = GetWindowFrameGeometry $hwnd
    $larger = [Drawing.Rectangle]::FromLTRB($geo.Window.Left, $geo.Window.Top, $geo.WorkArea.Right, $geo.WorkArea.Bottom)
    [void](SetRestoredWindowBounds $hwnd $larger)
    [void](WaitFor 'window resize to update remote terminal dimensions' {
        $grid.resizeCount -gt $baseline.resizeCount -and ($grid.columns -ne $baseline.columns -or $grid.rows -ne $baseline.rows)
    })
    CursorProbe $address "`e[18t" "`e[8;$($grid.rows);$($grid.columns)t" 'to report updated pane dimensions after window resize'
}
