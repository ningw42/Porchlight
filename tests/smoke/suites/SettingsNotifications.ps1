using namespace System.Windows.Automation

. "$PSScriptRoot/../fixture/SettingsWindow.ps1"
. "$PSScriptRoot/../fixture/OfflineViewer.ps1"
. "$PSScriptRoot/../fixture/NotificationLog.ps1"

function RecordedActions {
    Read-NotificationLog $log | ForEach-Object {
        $entry = $_
        switch ($entry.action) {
            chime { "chime:$($entry.sound)" }
            show { "show:$($entry.sessionId):$($entry.sound)" }
            withdraw { "withdraw:$($entry.sessionId)" }
            default { $entry.action }
        }
    }
}

function CheckNotificationRow($settings, $kind, [bool]$master, [bool]$enabled, $sound) {
    [void](WaitFor "$kind switch, sound, and preview ($master, $enabled, $sound)" {
        $toggle = FindId "${kind}Switch" $settings
        $picker = FindId "${kind}Sound" $settings
        $play = FindId "${kind}Preview" $settings
        $toggle.Current.IsEnabled -eq $master -and
            ($toggle.GetCurrentPattern([TogglePattern]::Pattern).Current.ToggleState -eq 'On') -eq $enabled -and
            $picker.Current.IsEnabled -eq ($master -and $enabled) -and
            $picker.GetCurrentPattern([SelectionPattern]::Pattern).Current.GetSelection()[0].Current.Name -ceq $sound -and
            $play.Current.IsEnabled -eq ($master -and $enabled -and $sound -cne 'None')
    })
}

# Hold EOF on a private settings stream until an actual gateway edge has updated the roster.
# Browse has no pane to mount, so the fixture can reach this point before Settings is ready.
function CheckPendingSettings([bool]$enabled, [switch]$arriveAfterReturn, [switch]$blockedBaseline) {
    $Startup = 'Browse'
    $name = 'porchlight-settings-' + [guid]::NewGuid().ToString('N')
    $log = Join-Path $scratch "$name.jsonl"
    $stream = [IO.Pipes.NamedPipeServerStream]::new($name, 'Out', 1, 'Byte', 'Asynchronous,CurrentUserOnly')
    $connected = $stream.WaitForConnectionAsync()
    try {
        Invoke-SmokeFixture -Instant -SettingsPath "\\.\pipe\$name" -NotificationLog $log -BeforeConnect {
            ActivateFixtureWindow
            if ($blockedBaseline) {
                $state.extraTargets = @{t77=@{address='t77'; name='build logs'; state='live'; status=@{app='codex'; state='blocked'}}}
            }
        } -Test {
            if (!$connected.Wait(3000)) { throw 'Viewer did not open the settings stream' }
            $data = [Text.Encoding]::UTF8.GetBytes("[notifications]`nenabled = $($enabled.ToString().ToLowerInvariant())`n")
            $stream.Write($data, 0, $data.Length)
            if ($blockedBaseline) {
                [void](WaitFor 'prompt from the silent baseline' { (FindId AgentsMode).Current.Name -ceq 'Agents, 1 needs attention' })
            }
            $window = $root.GetCurrentPattern([WindowPattern]::Pattern)
            $window.SetWindowVisualState('Minimized')
            [void](WaitFor 'minimized before startup arrival' { $window.Current.WindowVisualState -eq 'Minimized' })
            if ($arriveAfterReturn) {
                $window.SetWindowVisualState('Normal')
                ActivateFixtureWindow
                if ($blockedBaseline) {
                    SendCatalogEdit agent-resumed
                    [void](WaitFor 'baseline prompt is resolved in the foreground' { (FindId AgentsMode).Current.Name -ceq 'Agents' })
                }
            }
            SendAgentEvent status t77 @{status=@{app='codex'; state='blocked'}}
            [void](WaitFor 'roster before settings finish loading' { (FindId AgentsMode).Current.Name -ceq 'Agents, 1 needs attention' })
            if ((SettingsButton) -or (FindId ActivateNotice) -or (RecordedActions)) { throw 'Delivered before loading settings' }
            if (!$arriveAfterReturn) {
                $window.SetWindowVisualState('Normal')
                ActivateFixtureWindow
            }
            $stream.Dispose()
            [void](WaitFor 'settings loaded' { SettingsButton })
            if ($enabled) { [void](WaitFor 'backlogged card' { (FindId NoticeTitle).Current.Name -ceq 'build logs' }) }
            if ($arriveAfterReturn) {
                if (((RecordedActions) -join ',') -cne 'chime:Reminder') { throw 'Suppressed a foreground startup arrival after an empty background interval' }
            } elseif ((!$enabled -and (FindId ActivateNotice)) -or (RecordedActions)) { throw 'Announced or replayed a suppressed startup arrival' }
        }
    } finally { $stream.Dispose() }
}

$Startup = 'Default'
$scratch = Join-Path ([IO.Path]::GetTempPath()) ('porchlight-smoke-preferences-' + [guid]::NewGuid().ToString('N'))
$file = Join-Path $scratch 'settings.toml'
$log = Join-Path $scratch 'alerts.jsonl'
try {
    [void][IO.Directory]::CreateDirectory($scratch)
    CheckPendingSettings $false
    CheckPendingSettings $true
    CheckPendingSettings $true -arriveAfterReturn
    CheckPendingSettings $true -arriveAfterReturn -blockedBaseline
    $prefix = "[appearance]`nmode='Light' # keep`n[notifications]`nenabled = false # focus`n[notifications.future]`nextra=1`n"
    [IO.File]::WriteAllText($file, $prefix)
    Invoke-SmokeFixture -Instant -SettingsPath $file -NotificationLog $log -BeforeConnect {
        ActivateFixtureWindow
        $state.supportsLabel = $true
    } -Test {
        SendAgentEvent status t77 @{status=@{app='codex'; state='blocked'}}
        [void](WaitFor 'muted startup prompt still counts' { (FindId AgentsMode).Current.Name -ceq 'Agents, 1 needs attention' })
        $state.expectSeen = @{route='t74'; turn='0'}
        SendAgentEvent status t74 @{status=@{app='pi'; state='working'}}
        [void](WaitFor 'watched terminal still marked seen while muted' { !$state.expectSeen })
        $settings = OpenSettings -WaitForActivation
        SelectSettingsPage $settings Notifications
        CheckNotificationRow $settings NeedsInput $false $true Reminder
        CheckNotificationRow $settings Done $false $true Default
        $master = SettingsToggle $settings AgentNotificationsSwitch
        $master.Toggle()
        CheckNotificationRow $settings NeedsInput $true $true Reminder
        if ((FindId ActivateNotice) -or (RecordedActions)) { throw 'Opening preferences or enabling notifications replayed a prompt' }
        ChooseSound $settings NeedsInput Reminder SMS
        (WaitFor 'preview button after the popup closes' { FindId NeedsInputPreview $settings }).GetCurrentPattern([InvokePattern]::Pattern).Invoke()
        ChooseSound $settings Done Default None
        CheckNotificationRow $settings Done $true $true None
        [void](WaitFor 'selection and button each preview exactly once' { ((RecordedActions) -join ',') -ceq 'chime:SMS,chime:SMS' })
        SendCatalogEdit agent-resumed
        SendAgentEvent status t77 @{status=@{app='codex'; state='blocked'}}
        [void](WaitFor 'custom foreground chime and prompt card' {
            (FindId NoticeTitle).Current.Name -ceq 'build logs' -and ((RecordedActions) -join ',') -ceq 'chime:SMS,chime:SMS,chime:SMS'
        })
        $window = $root.GetCurrentPattern([WindowPattern]::Pattern)
        $window.SetWindowVisualState('Minimized')
        [void](WaitFor 'minimized behind Settings' {
            $window.Current.WindowVisualState -eq 'Minimized' -and [PorchlightChrome]::GetForegroundWindow() -eq [IntPtr]$settings.Current.NativeWindowHandle
        })
        SendAgentEvent status t75 @{status=@{app='pi'; state='blocked'}}
        SendCatalogEdit background-turn
        [void](WaitFor 'custom prompt and silent completion toasts' {
            (RecordedActions) -ccontains 'show:session/core-local/t75:SMS' -and (RecordedActions) -ccontains 'show:session/core-studio/t76:None' -and (FindId NoticeOverflow).Current.Name -ceq '+2 more'
        })
        (SettingsToggle $settings DoneSwitch).Toggle()
        CheckNotificationRow $settings Done $true $false None
        [void](WaitFor 'only the completion withdrawn' {
            (RecordedActions) -ccontains 'withdraw:session/core-studio/t76' -and (FindId NoticeOverflow).Current.Name -ceq '+1 more'
        })
        SendAgentEvent status t75 @{status=@{app='pi'; state='idle'}}
        [void](WaitFor 'disabled completion retracts superseded prompt' {
            (RecordedActions) -ccontains 'withdraw:session/core-local/t75' -and !(FindId NoticeOverflow) -and (FindId NoticeTitle).Current.Name -ceq 'build logs'
        })
        SendAgentEvent status t78 @{status=@{app='pi'; state='blocked'}}
        [void](WaitFor 'another prompt is still eligible' { (RecordedActions) -ccontains 'show:session/core-local/t78:SMS' })
        $master.Toggle()
        [void](WaitFor 'master clears all channels without clearing attention' {
            !(FindId ActivateNotice) -and (RecordedActions) -ccontains 'withdraw_all' -and (FindId AgentsMode).Current.Name -ceq 'Agents, 4 need attention'
        })
        $master.Toggle()
        CheckNotificationRow $settings Done $true $false None
        if (FindId ActivateNotice) { throw 'Master switch replayed suppressed alerts' }
        # MainWindow closes immediately with Settings still open.
        $master.Toggle()
    }
    if (![IO.File]::ReadAllText($file).StartsWith($prefix)) { throw 'Unrelated settings, comments or future notification keys changed' }
    Invoke-OfflineFixture -SettingsPath $file -NotificationLog $log -TestAndClose {
        $settings = OpenSettings
        SelectSettingsPage $settings Notifications
        CheckNotificationRow $settings NeedsInput $false $true SMS
        CheckNotificationRow $settings Done $false $false None
        (Pattern Close ([InvokePattern]::Pattern)).Invoke()
    }
    $expected = 'chime:SMS,chime:SMS,chime:SMS,show:session/core-local/t75:SMS,show:session/core-studio/t76:None,withdraw:session/core-studio/t76,withdraw:session/core-local/t75,show:session/core-local/t78:SMS,withdraw_all'
    if (((RecordedActions) -join ',') -cne $expected) { throw "Unexpected deliveries: $(RecordedActions)" }
} finally { if (Test-Path -LiteralPath $scratch) { Remove-Item -Recurse -Force -LiteralPath $scratch } }
