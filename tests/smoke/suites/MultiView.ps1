using namespace System.IO.Pipes
using namespace System.Windows.Automation

. "$PSScriptRoot/../fixture/TerminalProbes.ps1"
. "$PSScriptRoot/../fixture/SettingsWindow.ps1"
. "$PSScriptRoot/../fixture/ToggleSidebarWithViewer.ps1"
. "$PSScriptRoot/../fixture/ViewerRendererThreads.ps1"

function Drive($command, $expected) {
    $writer.WriteLine($command)
    $response = $reader.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(10)).GetAwaiter().GetResult()
    if ($response -cne $expected) { throw "Unexpected response to $command" }
}

$Startup = 'Default'
foreach ($instant in $false,$true) {
    $driver = 'porchlight-views-' + [guid]::NewGuid().ToString('N')
    $control = [NamedPipeServerStream]::new($driver, 'InOut', 1, 'Byte', 'Asynchronous,CurrentUserOnly')
    try {
        $ready = $control.WaitForConnectionAsync()
        Invoke-SmokeFixture -Instant:$instant -ChildEnvironment @{ PORCHLIGHT_HYPERLINK_FIXTURE=$driver } -Test {
            if (!$ready.Wait(3000)) { throw 'MultiView requires the HyperlinkFixture build.' }
            $reader = [IO.StreamReader]::new($control)
            $writer = [IO.StreamWriter]::new($control); $writer.AutoFlush = $true
            $remote = 'core-studio/t74'
            $state.auxiliary = $aux = [hashtable]::Synchronized(@{ nextTerminal=$remote; resizeCount=0 })
            (FindId SettingsButton).SetFocus()
            ActivateFixtureWindow
            FocusFixturePane t74
            $original = (WaitForTerminalText PaneHost $root 'Fixture t74').DocumentRange.GetEnclosingElement()
            Drive mount mounted
            $second = (WaitForTerminalText AuxiliaryHost $root "Fixture $remote").DocumentRange.GetEnclosingElement()
            [void](WaitFor 'only the auxiliary terminal to accept focus' {
                !$state.focusedAddress -and !$original.Current.IsEnabled -and $second.Current.HasKeyboardFocus -and $aux.focusedAddress -ceq $remote
            })
            [void](WaitFor 'two live terminal renderers' { [ViewerRendererThreads]::Count($viewer) -eq 2 })
            $aux.expectInputByte = [byte][char]'v'
            SendFixtureKey $root V
            [void](WaitFor 'keystroke on auxiliary channel' { $null -eq $aux.expectInputByte })
            CursorProbe t74 "covered output`e[5n" "`e[0n" 'to keep rendering while covered'
            foreach ($direction in 1,-1) {
                $columns = $aux.columns; $resizes = $aux.resizeCount
                ToggleSidebarWithViewer
                [void](WaitFor 'auxiliary grid to follow sidebar' { ($aux.columns - $columns) * $direction -gt 0 })
                if ($aux.resizeCount -ne $resizes + 1) { throw "Expected one auxiliary resize, got $($aux.resizeCount - $resizes)" }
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
            CheckLiveCursor t74 Steady Bar
            CheckLiveCursor $remote Steady Bar
            CloseSettings $settings
            $second.SetFocus()
            [void](WaitFor 'focused remote view after Settings' { $aux.focusedAddress -ceq $remote })
            $write = "`e]52;c;YWJj`a`e[5n"
            CursorProbe t74 $write "`e[0n" 'to reject covered clipboard write'
            Drive copies 0
            CursorProbe $remote $write "`e[0n" 'to authorize focused clipboard write'
            Drive copies 1
            # The same local file must be rejected by this remote view, even over a local workspace.
            $file = ([uri]::new($exePath)).AbsoluteUri
            CursorProbe $remote "`e[H`e]8;;$file`aLink`e]8;;`a`e[1;2H`e[5n" "`e[0n" 'to render a file link'
            $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($file)))
            Drive auxiliary-link "$digest 0 -"
            $aux.expectDetach = $aux.holdClose = $true
            $writer.WriteLine('dismiss')
            $dismissed = $reader.ReadLineAsync()
            [void](WaitFor 'auxiliary CLOSE' { $aux.awaitingAck })
            CheckTerminalFocus t74
            if ($dismissed.IsCompleted) { throw 'Workspace waited for the auxiliary CLOSE deadline' }
            SendCatalogEdit ack-auxiliary
            if ($dismissed.WaitAsync([TimeSpan]::FromSeconds(3)).GetAwaiter().GetResult() -cne 'dismissed') { throw 'Failed to release auxiliary' }
            [void](WaitFor 'only the original workspace renderer after dismissal' { [ViewerRendererThreads]::Count($viewer) -eq 1 })
            CheckScope core-local Work $localWork t74
            $after = (WaitForTerminalText PaneHost $root @('Fixture t74','covered output')).DocumentRange.GetEnclosingElement()
            if (!$original.Equals($after) -or !$after.Current.IsEnabled -or $aux.activeAddress) { throw 'Workspace was replaced or not restored' }
            function RefuseMount {
                $aux.nextTerminal = $remote; $aux.holdAttach = $true
                $writer.WriteLine('mount')
                [void](WaitFor 'auxiliary request to refuse' { !$aux.holdAttach })
                SendCatalogEdit refuse-attach
                if ($reader.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(3)).GetAwaiter().GetResult() -cne 'refused') { throw 'Expected refused mount' }
            }
            RefuseMount
            CheckTerminalFocus t74

            # Only a focused workspace may pass focus to a new view or reclaim it on failure.
            $button = FindId SettingsButton
            $button.SetFocus()
            RefuseMount
            if (!$button.Current.HasKeyboardFocus) { throw 'Refused auxiliary mount stole Settings focus' }
            $aux.nextTerminal = $remote
            Drive mount mounted
            if (!$button.Current.HasKeyboardFocus) { throw 'Successful auxiliary mount stole Settings focus' }
            # A native error after close must not poison the next mount or window shutdown.
            Drive fail-close armed
            $aux.expectDetach = $true
            Drive dismiss dismissed
            if (!$button.Current.HasKeyboardFocus) { throw 'Auxiliary dismissal stole Settings focus' }

            FocusFixturePane t74
            $aux.nextTerminal = $remote; $aux.holdAttach = $true
            $writer.WriteLine('mount')
            [void](WaitFor 'auxiliary request with the workspace already covered' { !$aux.holdAttach -and !$original.Current.IsEnabled })
            $button.SetFocus()
            SendCatalogEdit grant-attach
            if ($reader.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(3)).GetAwaiter().GetResult() -cne 'mounted') { throw 'Late mount failed' }
            if (!$button.Current.HasKeyboardFocus) { throw 'Late auxiliary grant stole focus' }
            # Leave both grants open for window shutdown.
        }
    } finally { $control.Dispose() }
}
