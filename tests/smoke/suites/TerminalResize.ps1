using namespace System.Windows.Automation

. "$PSScriptRoot/../fixture/TerminalProbes.ps1"

function SendKeyToViewer([int]$vk) {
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

Invoke-SmokeFixture -Test {
    if (!$state.activeAddress) { CommitTerminal $localWork t74 }
    $address = $state.activeAddress

    # Capture immutable baseline once the initial layout settles. FakeGateway strictly rejects
    # any unrequested CLOSE, unauthorized reattach, or other-channel DATA for the rest of the run.
    [void](WaitFor 'initial pane dimensions' { $state.rows -gt 0 -and $state.columns -gt 0 })
    $baseRows = $state.rows
    $baseCols = $state.columns
    $baseResizes = $state.resizeCount
    CursorProbe $address "`e[18t" "`e[8;${baseRows};${baseCols}t" 'to answer baseline size query'

    # Whole XTWINOPS resize request matching crash dumps must not crash or detach the viewer.
    CursorProbe $address "`e[8;59;248tafter-whole-resize`r`n" '' 'to consume whole XTWINOPS resize request'
    [void](WaitForTerminalText PaneHost $root @('after-whole-resize'))

    # Split XTWINOPS resize request across three separate output frames must leave adjacent text intact.
    CursorProbe $address "lead-`e[8;" '' 'to consume first chunk of split resize'
    CursorProbe $address '120;' '' 'to consume middle chunk of split resize'
    CursorProbe $address "200t-tail`r`n" '' 'to consume final chunk of split resize'
    [void](WaitForTerminalText PaneHost $root @('lead--tail'))

    # DECCOLM enable (?40h) + 132-column switch (?3h) must not crash, while sibling modes (25) still apply.
    CursorProbe $address "`e[?25l`e[?40;25h`e[?3hafter-deccolm`r`n" '' 'to consume DECCOLM sequence'
    [void](WaitForTerminalText PaneHost $root @('after-deccolm'))
    CursorProbe $address "`e[?40`$p`e[?25`$p" "`e[?40;2`$y`e[?25;1`$y" 'to keep mode 40 reset and preserve sibling mode 25'

    # Unrelated CSI starting with 8 (CUP row 8, col 1) still executes, and both renderer and gateway keep baseline size.
    CursorProbe $address "`e[8;1H`e[6n" "`e[8;1R" 'to execute unrelated CSI starting with 8'
    CursorProbe $address "`e[18t" "`e[8;${baseRows};${baseCols}t" 'to report unchanged baseline pane dimensions'
    if ($state.rows -ne $baseRows -or $state.columns -ne $baseCols -or $state.resizeCount -ne $baseResizes) {
        throw "Program resize requests altered pane size: $($baseCols)x$($baseRows) (resizes=$baseResizes) -> $($state.columns)x$($state.rows) (resizes=$($state.resizeCount))"
    }

    # Keystrokes still reach the same attached terminal without reconnecting.
    $state.expectInputByte = [byte][char]'k'
    SendKeyToViewer 75 # VK_K -> 'k'
    [void](WaitFor 'keystroke on the same channel after resize requests' { $null -eq $state.expectInputByte })

    # Resizing the Porchlight window still updates the remote terminal's dimensions and CSI 18t reports them.
    $bounds = $root.Current.BoundingRectangle
    $targetW = if ([int]$bounds.Width -gt 950) { [int]$bounds.Width - 180 } else { [int]$bounds.Width + 180 }
    $targetH = if ([int]$bounds.Height -gt 650) { [int]$bounds.Height - 120 } else { [int]$bounds.Height + 120 }
    [PorchlightChrome]::Resize($hwnd, $targetW, $targetH)
    [void](WaitFor 'window resize to update remote terminal dimensions' {
        $state.resizeCount -gt $baseResizes -and ($state.columns -ne $baseCols -or $state.rows -ne $baseRows)
    })
    CursorProbe $address "`e[18t" "`e[8;$($state.rows);$($state.columns)t" 'to report updated pane dimensions after window resize'
}
