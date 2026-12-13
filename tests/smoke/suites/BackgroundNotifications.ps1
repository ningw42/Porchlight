using namespace System.Windows.Automation

. "$PSScriptRoot/../fixture/OfflineViewer.ps1"
. "$PSScriptRoot/../fixture/SettingsWindow.ps1"

# A non-activating restore exercises the presenter change independently of either window's activation.
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class NoticeFixtureWindow {
    [DllImport("user32")] public static extern bool ShowWindowAsync(IntPtr hwnd, int command);
}
'@

function Read-NotificationLog { Get-Content -LiteralPath $log | ConvertFrom-Json }

$Startup = 'Default'
$scratch = Join-Path ([IO.Path]::GetTempPath()) ('porchlight-smoke-notices-' + [guid]::NewGuid().ToString('N'))
$log = Join-Path $scratch 'nested\alerts.jsonl'
try {
    Invoke-SmokeFixture -NotificationLog ([IO.Path]::GetRelativePath([Environment]::CurrentDirectory, $log)) -Instant -BeforeConnect {
        ActivateFixtureWindow
        $state.supportsRun = $true
    } -Test {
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
        [void](WaitFor 'other terminal card while Settings is active' { (FindId NoticeTitle).Current.Name -ceq 'loose first' })
        if (Read-NotificationLog) { throw 'Settings was treated as background' }

        $window = $root.GetCurrentPattern([WindowPattern]::Pattern)
        $window.SetWindowVisualState('Minimized')
        [void](WaitFor 'main window minimized with Settings still active' { $window.Current.WindowVisualState -eq 'Minimized' -and [PorchlightChrome]::GetForegroundWindow() -eq $settingsHwnd })
        SendAgentEvent status t74 @{status=@{app='codex'; state='idle'}}
        [void](WaitFor 'toast for the rendered terminal' { Read-NotificationLog | Where-Object { $_.action -ceq 'show' -and $_.address -ceq 't74' -and $_.kind -ceq 'Done' } })
        if ((FindId NoticeTitle).Current.Name -cne 'loose first' -or (FindId NoticeOverflow)) { throw 'Rendered terminal appeared in the card stack' }
        SendAgentEvent status t75 @{status=@{app='pi'; state='blocked'; kind='auth'; msg='private-message'; title='private-status-title'}}
        $entry = WaitFor 'flushed background prompt' { Read-NotificationLog | Where-Object address -CEQ 't75' }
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
        $button = WaitFor 'local prompt already in the card while away' {
            $b = FindId ActivateNotice
            if ($b.Current.Name -ceq 'Pi · Needs input: Auth, π - ScopeJobs, Local · Personal') { $b }
        }
        [void][NoticeFixtureWindow]::ShowWindowAsync($hwnd, 4) # SW_SHOWNOACTIVATE
        [void](WaitFor 'restoring the main window clears toasts without taking focus from Settings' {
            $window.Current.WindowVisualState -ne 'Minimized' -and [PorchlightChrome]::GetForegroundWindow() -eq $settingsHwnd -and
                (Read-NotificationLog | Where-Object action -CEQ 'withdraw_all')
        })
        # The rendered terminal's Done is still unread: restoring under Settings did not watch it.
        # Completing the pending tab creation now reveals that alert without displacing newer prompts.
        $state.catalogEdit.SetResult('confirm-create')
        [void](WaitFor 'unseen rendered alert joins the stack when its pane is left behind Settings' {
            (PaneMatches t82 't82 · fixture shell') -and (FindId NoticeOverflow).Current.Name -ceq '+2 more' -and [PorchlightChrome]::GetForegroundWindow() -eq $settingsHwnd
        })
        $window.SetWindowVisualState('Maximized')
        ActivateFixtureWindow
        if (![Automation]::Compare($button, (FindId ActivateNotice))) { throw 'Activation replaced the displayed card' }

        AuthorizeAttach t75
        $button.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
        [void](WaitFor 'original card opens its exact terminal without unmaximizing' {
            $window.Current.WindowVisualState -eq 'Maximized' -and [PorchlightChrome]::GetForegroundWindow() -eq $hwnd -and (PaneMatches t75 $personal.t75)
        })
        if ($CheckFocus) { CheckTerminalFocus t75 }
    }
    $entries = @(Read-NotificationLog)
    if (($entries.action -join ',') -cne 'show,show,show,withdraw,withdraw_all') {
        throw "Unexpected notification sequence: $($entries.action -join ',')"
    }
    if ($entries | Where-Object { $_.PSObject.Properties.Name -contains 'title' -or (($_ | ConvertTo-Json -Compress) -match 'ScopeJobs|private-|remote sibling') }) {
        throw 'Private terminal text reached the notification log'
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
    Invoke-OfflineFixture -NotificationLog '' -TestAndClose $expectLaunchError
    Invoke-OfflineFixture -ExtraArguments "--notification-log=$scratch\invalid.jsonl" -TestAndClose $expectLaunchError
    if (Test-Path -LiteralPath "$scratch\invalid.jsonl") { throw 'Conflicting flags opened a notification log' }
    Invoke-OfflineFixture -ExpectRelaunch -ExtraArguments '----AppNotificationActivated:old-instance','-Embedding' -TestAndClose {
        if ($adoptedCommandLine -match '----AppNotificationActivated:|-Embedding') { throw 'Windows can still see an orphan activation marker' }
        [void](WaitFor 'normal startup ignoring orphaned activation arguments' { (FindId SettingsButton).Current.IsEnabled })
        (Pattern Close ([InvokePattern]::Pattern)).Invoke()
    }
} finally { if (Test-Path -LiteralPath $scratch) { Remove-Item -Recurse -Force -LiteralPath $scratch } }
