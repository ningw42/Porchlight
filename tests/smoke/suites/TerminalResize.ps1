using namespace System.Windows.Automation

. "$PSScriptRoot/../fixture/TerminalProbes.ps1"

function WaitForPaneText($expected, $description) {
    [void](WaitFor $description {
        $hostElement = FindId PaneHost; if (!$hostElement) { return }
        $pane = $hostElement.FindFirst('Descendants', [PropertyCondition]::new([AutomationElement]::ClassNameProperty, 'TermControl'))
        $pattern = $null
        if ($pane -and $pane.TryGetCurrentPattern([TextPattern]::Pattern, [ref]$pattern)) {
            $pattern.DocumentRange.GetText(-1).Contains($expected)
        }
    })
}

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
    $channel = $state.activeChannel

    # PaneConnection receives TermControl's initial layout size before Start() sends terminal.attach.
    [void](WaitFor 'initial pane dimensions' { $state.rows -gt 0 -and $state.columns -gt 0 })
    $initialRows = $state.rows
    $initialCols = $state.columns
    CursorProbe $address "`e[18t" "`e[8;${initialRows};${initialCols}t" 'to answer baseline size query'

    # Whole XTWINOPS resize request matching crash dumps must not crash or detach the viewer.
    CursorProbe $address "`e[8;59;248tafter-whole-resize`r`n" '' 'to consume whole XTWINOPS resize request'
    WaitForPaneText 'after-whole-resize' 'output after whole resize request'
    if ($state.activeChannel -ne $channel) { throw "Unexpected reconnect after whole resize ($channel -> $($state.activeChannel))" }

    # Split XTWINOPS resize request across three separate output frames must leave adjacent text intact.
    CursorProbe $address "lead-`e[8;" '' 'to consume first chunk of split resize'
    CursorProbe $address '120;' '' 'to consume middle chunk of split resize'
    CursorProbe $address "200t-tail`r`n" '' 'to consume final chunk of split resize'
    WaitForPaneText 'lead--tail' 'adjacent text across split resize request'
    if ($state.activeChannel -ne $channel) { throw "Unexpected reconnect after split resize ($channel -> $($state.activeChannel))" }

    # DECCOLM enable (?40h) + 132-column switch (?3h) must not crash, while sibling modes (25) still apply.
    CursorProbe $address "`e[?25l`e[?40;25h`e[?3hafter-deccolm`r`n" '' 'to consume DECCOLM sequence'
    WaitForPaneText 'after-deccolm' 'output after DECCOLM sequence'
    CursorProbe $address "`e[?40`$p`e[?25`$p" "`e[?40;2`$y`e[?25;1`$y" 'to keep mode 40 reset and preserve sibling mode 25'
    if ($state.activeChannel -ne $channel) { throw "Unexpected reconnect after DECCOLM ($channel -> $($state.activeChannel))" }

    # Unrelated CSI starting with 8 (CUP row 8, col 1) and size query still work on the live renderer.
    CursorProbe $address "`e[8;1H`e[6n" "`e[8;1R" 'to execute unrelated CSI starting with 8'
    CursorProbe $address "`e[18t" "`e[8;$($state.rows);$($state.columns)t" 'to report unchanged actual pane dimensions'

    # Keystrokes still reach the same terminal channel without reconnecting.
    $inputDone = [Threading.Tasks.TaskCompletionSource[bool]]::new()
    $state.inputProbe = @{ expected='k'; done=$inputDone }
    SendKeyToViewer 75 # VK_K -> 'k'
    [void](WaitFor 'keystroke on the same channel after resize requests' { $inputDone.Task.IsCompletedSuccessfully })
    if ($state.activeChannel -ne $channel) { throw "Unexpected reconnect during input ($channel -> $($state.activeChannel))" }

    # Resizing the Porchlight window still updates the remote terminal's dimensions and CSI 18t reports them.
    $bounds = $root.Current.BoundingRectangle
    $resizes = $state.resizeCount
    $prevCols = $state.columns; $prevRows = $state.rows
    $targetW = if ([int]$bounds.Width -gt 950) { [int]$bounds.Width - 180 } else { [int]$bounds.Width + 180 }
    $targetH = if ([int]$bounds.Height -gt 650) { [int]$bounds.Height - 120 } else { [int]$bounds.Height + 120 }
    [PorchlightChrome]::Resize($hwnd, $targetW, $targetH)
    [void](WaitFor 'window resize to update remote terminal dimensions' {
        $state.resizeCount -gt $resizes -and ($state.columns -ne $prevCols -or $state.rows -ne $prevRows)
    })
    CursorProbe $address "`e[18t" "`e[8;$($state.rows);$($state.columns)t" 'to report updated pane dimensions after window resize'
}
