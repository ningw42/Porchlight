using namespace System.Windows.Automation

. "$PSScriptRoot/../fixture/OfflineViewer.ps1"

function Read-NotificationLog { Get-Content -LiteralPath $log | ConvertFrom-Json }

$Startup = 'Default'
$scratch = Join-Path ([IO.Path]::GetTempPath()) ('porchlight-smoke-notices-' + [guid]::NewGuid().ToString('N'))
$log = Join-Path $scratch 'nested\alerts.jsonl'
try {
    Invoke-SmokeFixture -NotificationLog ([IO.Path]::GetRelativePath([Environment]::CurrentDirectory, $log)) -Instant -BeforeConnect {
        ActivateFixtureWindow
    } -Test {
        $state.agentEvent = @{ type='status'; terminal='t74'; data=@{status=@{app='codex'; state='blocked'}} }
        $state.catalogEdit.SetResult('agent-event')
        [void](WaitFor 'watched prompt in the roster badge' { (FindId AgentsMode).Current.Name -ceq 'Agents, 1 needs attention' })
        if ((FindId ActivateNotice) -or (Get-Content -LiteralPath $log)) { throw 'Notified for the watched terminal' }

        $window = $root.GetCurrentPattern([WindowPattern]::Pattern)
        $window.SetWindowVisualState('Minimized')
        [void](WaitFor 'minimized fixture' { $window.Current.WindowVisualState -eq 'Minimized' -and [PorchlightChrome]::GetForegroundWindow() -ne $hwnd })
        $state.agentEvent = @{ type='status'; terminal='t75'; data=@{status=@{app='pi'; state='blocked'; kind='auth'; msg='private-message'; title='private-status-title'}} }
        $state.catalogEdit.SetResult('agent-event')
        [void](WaitFor 'flushed background prompt' { (Test-Path -LiteralPath $log) -and (Get-Content -LiteralPath $log) })
        $entry = Read-NotificationLog
        if ($entry.action -cne 'show' -or $entry.machineId -cne 'core-local' -or $entry.address -cne 't75' -or $entry.kind -cne 'NeedsInput' -or
            $entry.requestedInput -cne 'Auth' -or $entry.app -cne 'Pi' -or $entry.machineName -cne 'Local' -or $entry.spaceName -cne 'Personal') {
            throw 'Wrong background notification for the local prompt'
        }
        $state.catalogEdit.SetResult('background-turn')
        $done = WaitFor 'flushed remote completion' { Read-NotificationLog | Where-Object address -CEQ 'studio/t76' }
        if ($done.action -cne 'show' -or $done.machineId -cne 'core-studio' -or $done.kind -cne 'Done' -or
            $null -ne $done.requestedInput -or $done.app -cne 'Pi' -or $done.machineName -cne 'studio' -or $done.spaceName -cne 'Work') {
            throw 'Wrong background notification for the remote completion'
        }
        $state.catalogEdit.SetResult('agent-vanished')
        [void](WaitFor 'remote exit withdraws from the background' {
            Read-NotificationLog | Where-Object { $_.action -ceq 'withdraw' -and $_.machineId -ceq 'core-studio' -and $_.address -ceq 'studio/t76' }
        })
        $window.SetWindowVisualState('Maximized')
        ActivateFixtureWindow
        [void](WaitFor 'promoted local prompt and background withdrawal' {
            (FindId ActivateNotice).Current.Name -ceq 'Pi · Needs input: Auth, π - ScopeJobs, Local · Personal' -and
                (Read-NotificationLog | Where-Object { $_.action -ceq 'withdraw' -and $_.address -ceq 't75' })
        })

        AuthorizeAttach t75
        (Pattern ActivateNotice ([InvokePattern]::Pattern)).Invoke()
        [void](WaitFor 'promoted card opens its exact terminal without unmaximizing' {
            $window.Current.WindowVisualState -eq 'Maximized' -and [PorchlightChrome]::GetForegroundWindow() -eq $hwnd -and (PaneMatches t75 $personal.t75)
        })
        if ($CheckFocus) { CheckTerminalFocus t75 }
    }
    $entries = @(Read-NotificationLog)
    if (($entries.action -join ',') -cne 'show,show,withdraw,withdraw,withdraw,withdraw_all' -or $entries[3].machineId -cne 'core-local' -or $entries[3].address -cne 't75') {
        throw "Unexpected notification sequence: $($entries.action -join ',')"
    }
    if ($entries | Where-Object { $_.PSObject.Properties.Name -contains 'title' -or (($_ | ConvertTo-Json -Compress) -match 'ScopeJobs|private-|remote sibling') }) {
        throw 'Private terminal text reached the notification log'
    }
    # A recorder write failure on WithdrawAll must not strand a cancelled AppWindow.Closing event.
    $lockedLog = Join-Path $scratch 'locked.jsonl'
    Invoke-OfflineFixture -NotificationLog $lockedLog -TestAndClose {
        $reader = [IO.File]::Open($lockedLog, 'Open', 'Read', 'ReadWrite')
        try {
            $reader.Lock(0, 4096)
            (Pattern Close ([InvokePattern]::Pattern)).Invoke()
            if (!$viewer.WaitForExit(5000)) { throw 'Recorder write failure prevented window close' }
            if ($reader.Length -ne 0) { throw 'The fixture did not block the recorder write' }
        } finally { $reader.Dispose() }
    }
    $expectLaunchError = {
        [void](WaitFor 'invalid options rejected before settings and gateway startup' {
            (FindId Status).Current.Name -clike 'Launch settings:*' -and !(FindId SettingsButton).Current.IsEnabled
        })
        (Pattern Close ([InvokePattern]::Pattern)).Invoke()
    }
    Invoke-OfflineFixture -NotificationLog '' -TestAndClose $expectLaunchError
    Invoke-OfflineFixture -ExtraArguments "--notification-log=$scratch\invalid.jsonl" -TestAndClose $expectLaunchError
    if (Test-Path -LiteralPath "$scratch\invalid.jsonl") { throw 'Conflicting flags opened a notification log' }
    Invoke-OfflineFixture -ExpectRelaunch -ExtraArguments '----AppNotificationActivated:old-instance','-Embedding' -TestAndClose {
        if ($adoptedCommandLine -match '----AppNotificationActivated:|-Embedding') { throw 'Windows can still see an orphan activation marker' }
        [void](WaitFor 'normal startup ignoring orphaned activation arguments' { (FindId SettingsButton).Current.IsEnabled })
        (Pattern Close ([InvokePattern]::Pattern)).Invoke()
    }
} finally { if (Test-Path -LiteralPath $scratch) { Remove-Item -Recurse -Force -LiteralPath $scratch } }
