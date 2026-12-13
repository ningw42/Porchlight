using namespace System.Windows.Automation

. "$PSScriptRoot/../fixture/SettingsWindow.ps1"

function SendAgentEvent($type, $address, $data) {
    $state.agentEvent = @{ type=$type; terminal=$address; data=$data }
    $state.catalogEdit.SetResult('agent-event')
}

function WaitNotice($eyebrow, $title, $context, [int]$more = 0) {
    [void](WaitFor "$eyebrow, $title ($more more)" {
        $button = FindId ActivateNotice
        $pill = FindId NoticeOverflow
        $button -and !$button.Current.IsOffscreen -and !$button.Current.BoundingRectangle.IsEmpty -and
            $button.Current.Name -ceq "$eyebrow, $title, $context" -and
            (FindId Eyebrow).Current.Name -ceq $eyebrow -and (FindId NoticeTitle).Current.Name -ceq $title -and
            (FindId NoticeContext).Current.Name -ceq $context -and
            $(if ($more) { $pill.Current.Name -ceq "+$more more" } else { !$pill })
    })
}

function ResizeFixtureInDips($width, $height) {
    $scale = [PorchlightChrome]::GetDpiForWindow($hwnd) / 96.0
    [PorchlightChrome]::Resize($hwnd, $width * $scale, $height * $scale)
}

function CheckCardPlacement {
    $card = (FindId ActivateNotice).Current.BoundingRectangle
    $frame = (FindId WorkspaceFrame).Current.BoundingRectangle
    $scale = [PorchlightChrome]::GetDpiForWindow($hwnd) / 96.0
    $inset = 17 * $scale # Button sits inside the 16-DIP inset and 1-DIP surface stroke.
    if ($card.IsEmpty -or [Math]::Abs($frame.Right - $card.Right - $inset) -gt 1 -or
        [Math]::Abs($card.Top - $frame.Top - $inset) -gt 1 -or
        [Math]::Abs($card.Width - [Math]::Min(342 * $scale, $frame.Width - 2 * $inset)) -gt 1) {
        throw "Notice bounds $card do not fit top-right inside workspace $frame"
    }
}

$Startup = 'Default'
Invoke-SmokeFixture -Instant -BeforeConnect {
    ActivateFixtureWindow
    ResizeFixtureInDips 920 640
    $state.supportsLabel = $true # No seen write is authorized for an arrival or a dismissal.
    $state.extraTargets = @{ t78 = @{ address='t78'; state='live'; title='private@example.com' } }
} -Test {
    (Pattern AgentsMode ([SelectionItemPattern]::Pattern)).Select()
    ResizeFixtureInDips 700 540
    [void](WaitFor 'collapsed sidebar with settled terminal' { $toggle.Current.ToggleState -eq 'Off' -and !(FindId AgentRoster) -and $state.resizeCount -gt 0 })
    if ($CheckFocus) { CheckTerminalFocus t74 }
    $term = (FindId PaneHost).FindFirst('Descendants', [PropertyCondition]::new([AutomationElement]::ClassNameProperty, 'TermControl'))
    $bounds = $term.Current.BoundingRectangle; $resizes = $state.resizeCount

    SendAgentEvent status t77 @{status=@{app='codex'; state='blocked'; kind='permission'}}
    WaitNotice 'Codex · Needs input: Permission' 'loose first' 'Local · Unassigned'
    $state.catalogEdit.SetResult('background-turn') # A newer remote Done cannot displace a prompt.
    WaitNotice 'Codex · Needs input: Permission' 'loose first' 'Local · Unassigned' 1
    SendAgentEvent status t78 @{status=@{app='codex'; state='blocked'}}
    WaitNotice 'Needs input' 'Codex' 'Local · Unassigned' 2 # Rejected terminal title falls back to the app, once.
    CheckCardPlacement
    if ($CheckFocus) { CheckTerminalFocus t74 }

    (Pattern DismissNotice ([InvokePattern]::Pattern)).Invoke()
    WaitNotice 'Codex · Needs input: Permission' 'loose first' 'Local · Unassigned' 1
    if ($CheckFocus) { CheckTerminalFocus t74 }
    $state.catalogEdit.SetResult('agent-resumed')
    WaitNotice 'Pi · Done' 'remote sibling' 'studio · Work'
    if (!$bounds.Equals($term.Current.BoundingRectangle) -or $state.resizeCount -ne $resizes) { throw 'A notice moved or resized the terminal' }
    if ($CheckFocus) {
        $state.expectInputByte = 13
        SendFixtureKey $root Enter
        [void](WaitFor 'uninterrupted keyboard input on the original channel' { $null -eq $state.expectInputByte })
    }

    $state.expectSeen = @{ route='core-studio/t76'; turn='8' }
    AuthorizeAttach core-studio/t76
    (Pattern ActivateNotice ([InvokePattern]::Pattern)).Invoke()
    [void](WaitFor 'exact remote jump and seen write' { !$state.expectSeen -and !(FindId ActivateNotice) -and (PaneMatches core-studio/t76 $remoteWork['core-studio/t76']) })
    if ($CheckFocus) { CheckTerminalFocus core-studio/t76 }
    $toggle.Toggle()
    [void](WaitFor 'dismissed prompt is still unread in Agents' {
        (FindId AgentRow-core-local-t78).Current.Name -ceq 'Needs input, Codex, Local · Unassigned' -and (FindId AgentsMode).Current.Name -ceq 'Agents, 1 needs attention'
    })

    SendAgentEvent status studio/t74 @{status=@{app='pi'; state='blocked'}}
    WaitNotice 'Pi · Needs input' 'remote twin' 'studio · Work'
    $state.holdAttach = $true
    AuthorizeAttach core-studio/t74
    (Find-TerminalItem (FindId TerminalTabs) $viewer.Id $remoteWork['core-studio/t74']).GetCurrentPattern([SelectionItemPattern]::Pattern).Select()
    [void](WaitFor 'alerting tab selected but not yet attached' { $state.activeAddress -ceq 'core-studio/t74' })
    $settings = OpenSettings
    $settingsHwnd = [IntPtr]$settings.Current.NativeWindowHandle
    [void](WaitFor 'Settings active before attach completes' { [PorchlightChrome]::GetForegroundWindow() -eq $settingsHwnd })
    WaitNotice 'Pi · Needs input' 'remote twin' 'studio · Work'
    $state.catalogEdit.SetResult('grant-attach')
    [void](WaitFor 'ready tab withdraws its card without taking focus or marking it seen' {
        (PaneMatches core-studio/t74 $remoteWork['core-studio/t74']) -and !(FindId ActivateNotice) -and
            [PorchlightChrome]::GetForegroundWindow() -eq $settingsHwnd -and !$state.focusedAddress
    })
    $state.expectSeen = @{ route='core-studio/t74'; turn='0' }
    ActivateFixtureWindow
    [void](WaitFor 'return to the ready pane marks it seen' { !$state.expectSeen })
    CloseSettings $settings
}

Invoke-SmokeFixture -Instant -BeforeConnect { ActivateFixtureWindow } -Test {
    # Keep the sidebar open beside a workspace narrower than the normal card.
    $scale = [PorchlightChrome]::GetDpiForWindow($hwnd) / 96.0
    ResizeFixtureInDips 520 540
    [void](WaitFor 'narrow fixture window' { $root.Current.BoundingRectangle.Width -le 521 * $scale })
    if ($toggle.Current.ToggleState -eq 'Off') { $toggle.Toggle() }
    [void](WaitFor 'workspace narrower than a full notice' { (FindId WorkspaceFrame).Current.BoundingRectangle.Width -lt 344 * $scale })
    SendAgentEvent status studio/t76 @{status=@{app='pi'; state='blocked'; kind='question'}}
    WaitNotice 'Pi · Needs input: Question' 'remote sibling' 'studio · Work'
    CheckCardPlacement
    $stale = Pattern ActivateNotice ([InvokePattern]::Pattern)
    SendAgentEvent status t75 @{status=@{app='pi'; state='blocked'}}
    WaitNotice 'Pi · Needs input' 'π - ScopeJobs' 'Local · Personal' 1
    $state.catalogEdit.SetResult('agent-vanished')
    WaitNotice 'Pi · Needs input' 'π - ScopeJobs' 'Local · Personal'
    $toggle.Toggle()
    [void](WaitFor 'hidden sidebar before invoking a stale card' { !(FindId MachineBrowser) })
    $stale.Invoke() # Event already captured for the remote card. It must not jump to the replacement.
    [void](WaitFor 'visible stale-target feedback without opening the sidebar or replacing the pane' {
        $message = FindId WorkspaceStatus
        $message -and !$message.Current.IsOffscreen -and $message.Current.Name -ceq 'That terminal is no longer available.' -and
            $toggle.Current.ToggleState -eq 'Off' -and (PaneMatches t74 $localWork.t74)
    })
    (Pattern DismissWorkspaceStatus ([InvokePattern]::Pattern)).Invoke()
    [void](WaitFor 'dismissed stale feedback leaves the pane, sidebar, and queued notice alone' {
        !(FindId WorkspaceStatus) -and $toggle.Current.ToggleState -eq 'Off' -and (PaneMatches t74 $localWork.t74) -and
            (FindId NoticeTitle).Current.Name -ceq 'π - ScopeJobs'
    })
    SendAgentEvent labels t75 @{labels=@{'herdr.space'='sp2'; 'herdr.seen'='0'}}
    [void](WaitFor 'another client marking the prompt seen retracts the notice' { !(FindId ActivateNotice) })
    SendAgentEvent status t77 @{status=@{app='codex'; state='blocked'}}
    WaitNotice 'Codex · Needs input' 'loose first' 'Local · Unassigned'
    $oldDismiss = Pattern DismissNotice ([InvokePattern]::Pattern)
    SendAgentEvent status t77 @{status=@{app='codex'; state='idle'}}
    WaitNotice 'Codex · Done' 'loose first' 'Local · Unassigned'
    $oldDismiss.Invoke()
    SendAgentEvent status t78 @{status=@{app='pi'; state='blocked'}}
    WaitNotice 'Pi · Needs input' 'loose second' 'Local · Unassigned' 1 # Old × did not dismiss the replacement Done.
    $toggle.Toggle()
    $state.catalogEdit.SetResult('disconnect')
    [void](WaitFor 'disconnect clears the notice and workspace' { !(FindId ActivateNotice) -and !(FindId MachineBrowser).Current.IsEnabled })
}
