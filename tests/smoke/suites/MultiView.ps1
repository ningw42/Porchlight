using namespace System.IO.Pipes
using namespace System.Windows.Automation

. "$PSScriptRoot/../fixture/TerminalProbes.ps1"
. "$PSScriptRoot/../fixture/SettingsWindow.ps1"
. "$PSScriptRoot/../fixture/ToggleSidebarWithPane.ps1"
. "$PSScriptRoot/../fixture/ViewerRendererThreads.ps1"

function Drive($command, $expected) {
    $writer.WriteLine($command)
    $response = $reader.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(10)).GetAwaiter().GetResult()
    if ($response -cne $expected) { throw "Unexpected response to $command" }
}

function CheckZoom($text, $view, $sibling, [scriptblock]$WhileZoomed) {
    $originalCell = $view.cell; $colors = $view.colors; $updates = $view.factsCount
    $otherUpdates = $sibling.factsCount
    Drive zoom-in ok
    [void](WaitFor 'Ctrl+wheel up FACTS matching the zoomed cell' {
        $view.cell -cne $originalCell -and $view.cell -ceq (TerminalCellPixels $text 'Fixture')
    })
    if ($WhileZoomed) { & $WhileZoomed }
    Drive zoom-out ok
    [void](WaitFor 'Ctrl+wheel down FACTS matching the original cell' {
        $view.cell -ceq $originalCell -and (TerminalCellPixels $text 'Fixture') -ceq $originalCell
    })
    if ($view.colors -cne $colors -or $view.factsCount -ne $updates + 2 -or $sibling.factsCount -ne $otherUpdates) {
        throw 'Zoom in/out did not stay local to the target view'
    }
}

function CheckSharedGeometry($text) {
    $hidden = $state.roots.t76; $covered = $state.roots.t74
    $resizes = $hidden.resizeCount; $cell = $aux.cell; $colors = $aux.colors
    foreach ($change in 'scale','spacing') {
        Drive $change ok
        [void](WaitFor "$change FACTS on the hidden, covered and Backstage views" {
            $aux.cell -cne $cell -and $aux.cell -ceq (TerminalCellPixels $text 'Fixture') -and
                $hidden.cell -ceq $aux.cell -and $covered.cell -ceq $aux.cell
        })
        Drive "restore-$change" ok
        [void](WaitFor "restored cells after $change" { $aux.cell -ceq $cell -and $hidden.cell -ceq $cell -and $covered.cell -ceq $cell })
        if ($hidden.resizeCount -ne $resizes -or $hidden.colors -cne $colors -or $covered.colors -cne $colors -or $aux.colors -cne $colors) {
            throw "$change resized the hidden grid or changed the colors"
        }
    }
}

function SelectCard {
    (Pattern SpaceBackstage ([InvokePattern]::Pattern)).Invoke()
    [void](WaitFor 'Backstage search focus' { (FindId BackstageSearch).Current.HasKeyboardFocus })
    SendFixtureKey $root Enter
}

function RequestCard([switch]$Hold) {
    $aux.nextTerminal = $remote
    $aux.holdAttach = $Hold.IsPresent
    SelectCard
    [void](WaitFor 'card request covering the pane' { !$aux.nextTerminal -and !$original.Current.IsEnabled })
}

function DismissCard {
    $aux.expectDetach = $true
    (Pattern DismissBackstage ([InvokePattern]::Pattern)).Invoke()
    CheckTerminalFocus t74
}

$Startup = 'Default'
foreach ($instant in $false,$true) {
    $driver = 'porchlight-views-' + [guid]::NewGuid().ToString('N')
    $control = [NamedPipeServerStream]::new($driver, 'InOut', 1, 'Byte', 'Asynchronous,CurrentUserOnly')
    try {
        $ready = $control.WaitForConnectionAsync()
        Invoke-SmokeFixture -Instant:$instant -ChildEnvironment @{ PORCHLIGHT_HYPERLINK_FIXTURE=$driver } -BeforeConnect {
            $state.extraTargets = @{
                'core-studio/t85' = @{ address='studio/t85'; name='helper'; state='live'; parent='t74' }
            }
        } -Test {
            if (!$ready.Wait(3000)) { throw 'MultiView requires the HyperlinkFixture build.' }
            $reader = [IO.StreamReader]::new($control)
            $writer = [IO.StreamWriter]::new($control); $writer.AutoFlush = $true
            $remote = 'core-studio/t85'
            $state.auxiliary = $aux = [hashtable]::Synchronized(@{ resizeCount=0 })
            (FindId SettingsButton).SetFocus()
            ActivateFixtureWindow
            CommitTerminal $localWork t76
            CommitTerminal $localWork t74
            FocusFixturePane t74
            # Toggling the sidebar while typing must preserve the uncovered pane, just like a card.
            ToggleSidebarWithPane
            CheckTerminalFocus t74
            ToggleSidebarWithPane
            CheckTerminalFocus t74
            $paneText = WaitForTerminalText PaneHost $root 'Fixture t74'
            $original = $paneText.DocumentRange.GetEnclosingElement()
            CheckZoom $paneText $state.roots.t74 $state.roots.t76 -WhileZoomed {
                $pane = $state.roots.t74
                $zoomed = $pane.cell; $beforeEdit = $pane.factsCount
                $settings = OpenSettings
                SelectSettingsPage $settings Terminal
                SelectSegmentedOption $settings CursorShapePicker Underscore 'cursor shape'
                CloseSettings $settings
                ActivateFixtureWindow
                if ((TerminalCellPixels $paneText 'Fixture') -cne $zoomed -or $pane.factsCount -ne $beforeEdit) {
                    throw 'Cursor edit changed zoom or emitted FACTS'
                }
                CommitTerminal $localWork t76
                CommitTerminal $localWork t74
                if ($pane.cell -cne $zoomed -or (TerminalCellPixels $paneText 'Fixture') -cne $zoomed) { throw 'Warm switch lost zoom' }
            }
            # Fail after subscribing, before parenting. No attach is authorized until the same host retries.
            Drive fail-mount armed
            SelectCard
            [void](WaitFor 'failed native mount released before retry' {
                $original.Current.IsEnabled -and !(FindId BackstageCard) -and [ViewerRendererThreads]::Count($viewer) -eq 2 -and
                    (FindId Status).Current.Name -ceq 'Could not host the Backstage terminal.'
            })
            Drive check-fault-cleared ok
            $button = FindId SettingsButton
            RequestCard -Hold
            $button.SetFocus()
            SendCatalogEdit refuse-attach
            [void](WaitFor 'refused card dismissed with its notice' {
                $original.Current.IsEnabled -and !(FindId BackstageCard) -and
                    (FindId Status).Current.Name -ceq 'Core refused the attachment. Select a live program.'
            })
            if (!$button.Current.HasKeyboardFocus) { throw 'An attach refusal stole Settings focus' }

            RequestCard
            $cardText = WaitForTerminalText BackstageCard $root "Fixture $remote"
            $second = $cardText.DocumentRange.GetEnclosingElement()
            CheckZoom $cardText $aux $state.roots.t74
            CheckSharedGeometry $cardText
            [void](WaitFor 'only the auxiliary terminal to accept focus' {
                !$state.focusedAddress -and !$original.Current.IsEnabled -and $second.Current.HasKeyboardFocus -and $aux.focusedAddress -ceq $remote
            })
            if (!(StatusHidden)) { throw 'A successful card retry left the previous refusal visible' }
            [void](WaitFor 'two cached pane renderers and one Backstage renderer' { [ViewerRendererThreads]::Count($viewer) -eq 3 })
            $aux.expectInputByte = [byte][char]'v'
            SendFixtureKey $root V
            [void](WaitFor 'keystroke on auxiliary channel' { $null -eq $aux.expectInputByte })
            CursorProbe t74 "covered output`e[5n" "`e[0n" 'to keep rendering while covered'
            foreach ($direction in 1,-1) {
                $columns = $aux.columns; $resizes = $aux.resizeCount
                ToggleSidebarWithPane
                [void](WaitFor 'auxiliary grid to follow sidebar' { ($aux.columns - $columns) * $direction -gt 0 })
                if ($aux.resizeCount -ne $resizes + 1) { throw "Expected one card resize, got $($aux.resizeCount - $resizes)" }
                if (!$second.Current.HasKeyboardFocus -or $state.focusedAddress) { throw 'Sidebar stole auxiliary focus' }
            }
            # An explicit keyboard toggle belongs to the button, not the previously focused pane.
            $sidebar = FindId SidebarToggle
            $sidebar.SetFocus()
            foreach ($expected in 'Off','On') {
                SendFixtureKey $root Spacebar
                [void](WaitFor "keyboard sidebar toggle $expected" { $toggle.Current.ToggleState -eq $expected })
                if (!$sidebar.Current.HasKeyboardFocus) { throw 'Keyboard sidebar toggle restored stale terminal focus' }
            }
            $second.SetFocus()
            # Only this private build counts clipboard writes instead of touching the system clipboard.
            Drive copies 0
            $settings = OpenSettings -WaitForActivation
            SelectSettingsPage $settings Terminal
            SetSteadyCursor $settings Bar
            (SettingsToggle $settings AllowOsc52ClipboardWriteSwitch).Toggle()
            CheckLiveCursor t76 Steady Bar # Hidden, but still applying live settings and responding on its own channel.
            CheckLiveCursor t74 Steady Bar
            CheckLiveCursor $remote Steady Bar
            CloseSettings $settings
            $second.SetFocus()
            [void](WaitFor 'focused remote view after Settings' { $aux.focusedAddress -ceq $remote })
            $write = "`e]52;c;YWJj`a`e[5n"
            CursorProbe t76 $write "`e[0n" 'to reject hidden clipboard write'
            CursorProbe t74 $write "`e[0n" 'to reject covered clipboard write'
            Drive copies 0
            CursorProbe $remote $write "`e[0n" 'to authorize focused clipboard write'
            Drive copies 1
            # The same local file must be rejected by this remote view, even over a local pane.
            $file = ([uri]::new($exePath)).AbsoluteUri
            CursorProbe $remote "`e[H`e]8;;$file`aLink`e]8;;`a`e[1;2H`e[5n" "`e[0n" 'to render a file link'
            $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($file)))
            Drive card-link "$digest 0 -"
            $aux.holdClose = $true
            DismissCard
            [void](WaitFor 'card CLOSE before the gateway acknowledges it' { $aux.awaitingAck })
            if (!$original.Current.HasKeyboardFocus) { throw 'Pane focus waited for the card attachment to end' }
            SendCatalogEdit ack-auxiliary
            [void](WaitFor 'only pane renderers after dismissal' { [ViewerRendererThreads]::Count($viewer) -eq 2 })
            CheckScope core-local Work $localWork t74
            CommitTerminal $localWork t76
            CheckTerminalFocus t76
            Drive copies 1 # No deferred OSC 52 write on reveal.
            CommitTerminal $localWork t74
            CheckTerminalFocus t74
            $after = (WaitForTerminalText PaneHost $root @('Fixture t74','covered output')).DocumentRange.GetEnclosingElement()
            if (!$original.Equals($after) -or !$after.Current.IsEnabled -or $aux.activeAddress) { throw 'Pane was replaced or not restored' }
            RequestCard -Hold
            SendCatalogEdit refuse-attach
            CheckTerminalFocus t74
            $toggle.Toggle()
            [void](WaitFor 'refused card notice with sidebar collapsed' {
                (FindId PaneStatus).Current.Name -ceq 'Core refused the attachment. Select a live program.'
            })
            $toggle.Toggle()
            [void](WaitFor 'sidebar restored after refusal' { FindId MachineBrowser })

            RequestCard
            [void](WaitForTerminalText BackstageCard $root "Fixture $remote")
            [void](WaitFor 'focused card before stream loss' { $aux.focusedAddress -ceq $remote })
            $button.SetFocus()
            [void](WaitFor 'focus-out on the live card channel' { $button.Current.HasKeyboardFocus -and !$aux.focusedAddress })
            SendCatalogEdit stream-end $remote @{reason='holder_lost'}
            [void](WaitFor 'disconnected card dismissed with its diagnostic' {
                $original.Current.IsEnabled -and !(FindId BackstageCard) -and
                    (FindId Status).Current.Name -ceq 'Terminal stream lost; no program exit confirmed.'
            })
            if (!$button.Current.HasKeyboardFocus) { throw 'A disconnected card stole Settings focus' }

            # Explicit dismissal restores pane focus even from outside the card.
            # A native error after close must not poison the next mount or shutdown.
            RequestCard
            [void](WaitForTerminalText BackstageCard $root "Fixture $remote")
            Drive fail-close armed
            $button.SetFocus()
            DismissCard
            [void](WaitFor 'pane renderers after a close error' { [ViewerRendererThreads]::Count($viewer) -eq 2 })
            Drive check-fault-cleared ok

            RequestCard -Hold
            $button.SetFocus()
            SendCatalogEdit grant-attach
            [void](WaitForTerminalText BackstageCard $root "Fixture $remote")
            if (!$button.Current.HasKeyboardFocus) { throw 'Late card grant stole Settings focus' }
            if ($instant) {
                Drive hold-hidden armed
                [void](StartCursorProbe t76 'held output' '')
                $blocked = $reader.ReadLineAsync()
                [void](WaitFor 'hidden terminal view callback held' { $blocked.IsCompletedSuccessfully -and $blocked.Result -ceq 'blocked' })
                try {
                    SendCatalogEdit disconnect -NoWait
                    [void](WaitFor 'disconnect UI and only the blocked renderer retained' {
                        (FindId Status).Current.Name -like 'Connection lost*' -and !(FindId BackstageCard) -and
                            (PaneMatches $null '') -and [ViewerRendererThreads]::Count($viewer) -eq 1
                    })
                } finally { $writer.WriteLine('release') }
                [void](WaitFor 'last renderer released after callback return' { [ViewerRendererThreads]::Count($viewer) -eq 0 })
            } else {
                # Hold the last DATA while the catalog and CLOSE retire the displayed pane behind the card.
                Drive hold-exit armed
                [void](StartCursorProbe t74 ([byte[]](65, 0xe2)) '')
                $blocked = $reader.ReadLineAsync()
                [void](WaitFor 'last pane write held' { $blocked.IsCompletedSuccessfully -and $blocked.Result -ceq 'blocked' })
                try {
                    SendCatalogEdit finish-terminal t74
                    [void](WaitFor 'removed tab with pane still mounted' { (TabsMatch @($localWork.t76) '') -and (PaneMatches t74 $localWork.t74) })
                    SendCatalogEdit stream-end t74 @{reason='exited'; exit_code=0}
                    [void](WaitFor 'pane retirement during exit drain' { PaneMatches $null '' })
                } finally { Drive release flushed }
                [void](WaitFor 'exit follows to the warm sibling behind the card' { PaneMatches t76 $localWork.t76 })
            }
        }
    } finally { $control.Dispose() }
}
