using namespace System.Windows.Automation

. "$PSScriptRoot/../fixture/OfflineViewer.ps1"
. "$PSScriptRoot/../fixture/SettingsWindow.ps1"
. "$PSScriptRoot/../fixture/NotificationLog.ps1"

function Read-RecordedToast($sessionId) {
    Read-NotificationLog $log | Where-Object { $_.action -ceq 'show' -and $_.sessionId -ceq $sessionId }
}

$Startup = 'Default'
$scratch = Join-Path ([IO.Path]::GetTempPath()) ('porchlight-smoke-notices-' + [guid]::NewGuid().ToString('N'))
$log = Join-Path $scratch 'nested\alerts.jsonl'
try {
    Invoke-SmokeFixture -NotificationLog ([IO.Path]::GetRelativePath([Environment]::CurrentDirectory, $log)) -Instant -BeforeConnect {
        ActivateFixtureWindow
        $state.supportsRun = $true
    } -Test {
        # Both later prompts must come from already-attached, hidden Roots.
        SelectSpace core-local Tools $tools t77
        SelectSpace core-local Personal $personal t75
        SelectSpace core-local Work $localWork t74
        SendAgentEvent status t74 @{status=@{app='codex'; state='blocked'}}
        [void](WaitFor 'watched prompt in the roster badge' { (FindId AgentsMode).Current.Name -ceq 'Agents, 1 needs attention' })
        if ((FindId ActivateNotice) -or (Get-Content -LiteralPath $log)) { throw 'Notified for the watched terminal' }

        # Hold the reply so a new pane can become ready later without any input to the main window.
        $state.expectRun = @{ route='t82'; address='t82'; space='sp1' }
        (FindId AddButton (FindId TerminalTabs)).GetCurrentPattern([InvokePattern]::Pattern).Invoke()
        [void](WaitFor 'pending tab creation' { $state.runSpace -ceq 'sp1' })
        $settings = OpenSettings -WaitForActivation
        $settingsHwnd = [IntPtr]$settings.Current.NativeWindowHandle
        SendAgentEvent status t77 @{status=@{app='codex'; state='blocked'}}
        [void](WaitFor 'other terminal card while Settings is active' { (FindId NoticeTitle).Current.Name -ceq 'build logs' })
        $alerts = @(WaitFor 'flushed Settings notification' { Get-Content -LiteralPath $log })
        if ($alerts.Count -ne 1 -or $alerts[0] -cne '{"action":"chime","sound":"Reminder"}') {
            throw 'Expected only a NeedsInput chime while Settings was active'
        }

        $window = $root.GetCurrentPattern([WindowPattern]::Pattern)
        $window.SetWindowVisualState('Minimized')
        [void](WaitFor 'main window minimized with Settings still active' { $window.Current.WindowVisualState -eq 'Minimized' -and [PorchlightChrome]::GetForegroundWindow() -eq $settingsHwnd })
        SendAgentEvent status t74 @{status=@{app='codex'; state='idle'}}
        $rendered = WaitFor 'toast for the rendered terminal' { Read-RecordedToast 'session/core-local/t74' }
        if ($rendered.kind -cne 'Done' -or $rendered.sound -cne 'Default') { throw 'Expected a completion for the rendered terminal' }
        if ((FindId NoticeTitle).Current.Name -cne 'build logs' -or (FindId NoticeOverflow)) { throw 'Rendered terminal appeared in the card stack' }
        SendAgentEvent status t75 @{status=@{app='pi'; state='blocked'; kind='auth'; msg='private-message'; title='private-status-title'}}
        $entry = WaitFor 'flushed background prompt' { Read-RecordedToast 'session/core-local/t75' }
        if ($entry.kind -cne 'NeedsInput' -or $entry.sound -cne 'Reminder' -or
            $entry.requestedInput -cne 'Auth' -or $entry.app -cne 'Pi' -or $entry.machineName -cne 'Local' -or $entry.spaceName -cne 'Personal') {
            throw 'Wrong background notification for the local prompt'
        }
        SendCatalogEdit background-turn -NoWait
        $done = WaitFor 'flushed remote completion' { Read-RecordedToast 'session/core-studio/t76' }
        if ($done.kind -cne 'Done' -or $done.sound -cne 'Default' -or
            $null -ne $done.requestedInput -or $done.app -cne 'Pi' -or $done.machineName -cne 'studio' -or $done.spaceName -cne 'Work') {
            throw 'Wrong background notification for the remote completion'
        }
        SendCatalogEdit agent-vanished -NoWait
        [void](WaitFor 'remote exit withdraws from the background' {
            Read-NotificationLog $log | Where-Object { $_.action -ceq 'withdraw' -and $_.sessionId -ceq 'session/core-studio/t76' }
        })
        $button = WaitFor 'local prompt already in the card while away' {
            $b = FindId ActivateNotice
            if ($b.Current.Name -ceq 'Pi · Needs input: Auth, π - ScopeJobs, Local · Personal') { $b }
        }
        [void][PorchlightChrome]::ShowWindowAsync($hwnd, 4) # SW_SHOWNOACTIVATE
        [void](WaitFor 'restoring the main window clears toasts without taking focus from Settings' {
            $window.Current.WindowVisualState -ne 'Minimized' -and [PorchlightChrome]::GetForegroundWindow() -eq $settingsHwnd -and
                (Read-NotificationLog $log | Where-Object action -CEQ 'withdraw_all')
        })
        # The rendered terminal's Done is still unread: restoring under Settings did not watch it.
        # Completing the pending tab creation now reveals that alert without displacing newer prompts.
        SendCatalogEdit confirm-create -NoWait
        [void](WaitFor 'unseen rendered alert joins the stack when its pane is left behind Settings' {
            (PaneMatches t82 't82 · fixture shell') -and (FindId NoticeOverflow).Current.Name -ceq '+2 more' -and [PorchlightChrome]::GetForegroundWindow() -eq $settingsHwnd
        })
        $window.SetWindowVisualState('Maximized')
        ActivateFixtureWindow
        if (![Automation]::Compare($button, (FindId ActivateNotice))) { throw 'Activation replaced the displayed card' }

        $button.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
        [void](WaitFor 'original card opens its exact terminal without unmaximizing' {
            $window.Current.WindowVisualState -eq 'Maximized' -and [PorchlightChrome]::GetForegroundWindow() -eq $hwnd -and (PaneMatches t75 $personal.t75)
        })
        if ($CheckFocus) { CheckTerminalFocus t75 }
    }
    $entries = @(Read-NotificationLog $log)
    if (($entries.action -join ',') -cne 'chime,show,show,show,withdraw,withdraw_all') {
        throw "Unexpected notification sequence: $($entries.action -join ',')"
    }
    $unusedLog = Join-Path $scratch 'unused.jsonl'
    Invoke-OfflineFixture -NotificationLog $unusedLog -TestAndClose { (Pattern Close ([InvokePattern]::Pattern)).Invoke() }
    if ((Get-Item -LiteralPath $unusedLog).Length) { throw 'Shutdown withdrew a background notification that was never sent' }
    $expectLaunchError = {
        [void](WaitFor 'invalid options rejected before settings and gateway startup' {
            (FindId Status).Current.Name -clike 'Launch settings:*' -and !(FindId SettingsButton).Current.IsEnabled
        })
        (Pattern Close ([InvokePattern]::Pattern)).Invoke()
    }
    # The first invalid option still wins, including across the client/backend boundary.
    Invoke-OfflineFixture -NotificationLog "$scratch\invalid.jsonl" -ExtraArguments '--unknown=value','--ss01=2' -TestAndClose {
        [void](WaitFor 'unknown backend option rejected before opening the log' {
            (FindId Status).Current.Name -ceq 'Launch settings: Unknown launch option. See README. Correct the options and reopen Porchlight.'
        })
        (Pattern Close ([InvokePattern]::Pattern)).Invoke()
    }
    if (Test-Path -LiteralPath "$scratch\invalid.jsonl") { throw 'Invalid backend arguments opened a notification log' }
    Invoke-OfflineFixture -NotificationLog '' -TestAndClose $expectLaunchError
    Invoke-OfflineFixture -ExtraArguments "--notification-log=$scratch\invalid.jsonl" -TestAndClose $expectLaunchError
    if (Test-Path -LiteralPath "$scratch\invalid.jsonl") { throw 'Conflicting flags opened a notification log' }
    Invoke-OfflineFixture -ExpectRelaunch -ExtraArguments '----AppNotificationActivated:old-instance','-Embedding' -TestAndClose {
        if ($adoptedCommandLine -match '----AppNotificationActivated:|-Embedding') { throw 'Windows can still see an orphan activation marker' }
        [void](WaitFor 'normal startup ignoring orphaned activation arguments' { (FindId SettingsButton).Current.IsEnabled })
        (Pattern Close ([InvokePattern]::Pattern)).Invoke()
    }
} finally { if (Test-Path -LiteralPath $scratch) { Remove-Item -Recurse -Force -LiteralPath $scratch } }
