using namespace System.Windows.Automation

. "$PSScriptRoot/../fixture/SettingsWindow.ps1"

function WaitNotice($app, $status, $title, $context, [int]$more = 0) {
    $heading = if ($app -ceq $title) { $status } else { "$app · $status" }
    [void](WaitFor "$heading, $title ($more more)" {
        $button = FindId ActivateNotice
        $pill = FindId NoticeOverflow
        $eyebrow = FindId Eyebrow
        # The icon name follows the tooltip even when the spoken heading omits a duplicate app.
        $button -and !$button.Current.IsOffscreen -and !$button.Current.BoundingRectangle.IsEmpty -and
            $button.Current.Name -ceq "$heading, $title, $context" -and
            $eyebrow.Current.Name -ceq $status -and (LeadingProgramIcon $button $app 14 $eyebrow.Current.BoundingRectangle) -and
            (FindId NoticeTitle).Current.Name -ceq $title -and (FindId NoticeContext).Current.Name -ceq $context -and
            $(if ($more) { $pill.Current.Name -ceq "+$more more" } else { !$pill })
    })
}

function CheckCardPlacement {
    $card = (FindId ActivateNotice).Current.BoundingRectangle
    $frame = (FindId TerminalArea).Current.BoundingRectangle
    $scale = [PorchlightChrome]::GetDpiForWindow($hwnd) / 96.0
    # WinUI rounds each 1-DIP stroke separately from the 16-DIP margin and 344-DIP surface.
    $stroke = [Math]::Round($scale, [MidpointRounding]::AwayFromZero)
    $inset = 16 * $scale + $stroke
    if ($card.IsEmpty -or [Math]::Abs($frame.Right - $card.Right - $inset) -gt 1 -or
        [Math]::Abs($card.Top - $frame.Top - $inset) -gt 1 -or
        [Math]::Abs($card.Width - [Math]::Min(344 * $scale - 2 * $stroke, $frame.Width - 2 * $inset)) -gt 1) {
        throw "Notice bounds $card do not fit top-right inside terminal area $frame"
    }
}

$Startup = 'Default'
if ($CheckFocus) {
    Invoke-SmokeFixture -BeforeConnect { ActivateFixtureWindow } -Test {
        SendAgentEvent status t75 @{status=@{app='pi'; state='blocked'}}
        WaitNotice Pi 'Needs input' 'π - ScopeJobs' "$localHostName · Personal"
        $header = FindId TerminalTab-tab/core-local/t74
        $header.SetFocus()
        [void](WaitFor 'outgoing tab header has focus' { $header.Current.HasKeyboardFocus })
        AuthorizeAttach t75
        (Pattern ActivateNotice ([InvokePattern]::Pattern)).Invoke()
        CheckScope core-local Personal $personal t75
        CheckTerminalFocus t75
    }

    Invoke-SmokeFixture -Instant -BeforeConnect {
        ActivateFixtureWindow
        $state.extraTargets = @{ t85 = @{address='t85'; name='Review'; state='live'; parent='t74'} }
        $state.auxiliary = [hashtable]::Synchronized(@{nextTerminal='t85'; resizeCount=0})
    } -Test {
        $toggle.Toggle()
        [void](WaitFor 'sidebar hidden before opening Backstage' { !(FindId MachineBrowser) })
        (Pattern SpaceBackstage ([InvokePattern]::Pattern)).Invoke()
        [void](WaitFor 'Backstage picker focused' { (FindId BackstageSearch).Current.HasKeyboardFocus })
        SendFixtureKey $root Enter
        [void](WaitFor 'Backstage covering the pane' { $state.auxiliary.focusedAddress -ceq 't85' })
        SendAgentEvent status studio/t76 @{status=@{app='pi'; state='blocked'}}
        WaitNotice Pi 'Needs input' 'remote sibling' 'studio · Work'
        $stale = Pattern ActivateNotice ([InvokePattern]::Pattern)
        SendCatalogEdit agent-vanished -NoWait
        [void](WaitFor 'notice withdrawn over Backstage' { !(FindId ActivateNotice) } -FastPoll)
        $stale.Invoke()
        [void](WaitFor 'stale feedback visible without replacing the Backstage card' {
            $message = FindId PaneStatus
            $message -and !$message.Current.IsOffscreen -and $message.Current.Name -ceq 'That terminal is no longer available.' -and
                $state.auxiliary.focusedAddress -ceq 't85' -and $toggle.Current.ToggleState -eq 'Off'
        })
        $state.auxiliary.expectDetach = $true
        (Pattern DismissBackstage ([InvokePattern]::Pattern)).Invoke()
        CheckTerminalFocus t74
    }
}

Invoke-SmokeFixture -Instant -BeforeConnect {
    ActivateFixtureWindow
    ResizeFixtureInDips 920 640
    $state.supportsLabel = $true # No seen write is authorized for an arrival or a dismissal.
    $state.extraTargets = @{ t78 = @{ address='t78'; state='live'; title='private@example.com' } }
} -Test {
    SelectSpace core-studio Work $remoteWork core-studio/t74
    CommitTerminal $remoteWork core-studio/t76
    # Losing a hidden stream leaves its tab available for a later cold retry.
    SendCatalogEdit stream-end core-studio/t74 @{reason='holder_lost'}
    CheckScope core-studio Work $remoteWork core-studio/t76
    SelectSpace core-local Work $localWork t74
    (Pattern AgentsMode ([SelectionItemPattern]::Pattern)).Select()
    ResizeAcrossSidebarThreshold 700 540
    [void](WaitFor 'hidden agent roster and resized terminal' { !(FindId AgentRoster) -and $state.roots.t74.resizeCount -gt 0 })
    if ($CheckFocus) { CheckTerminalFocus t74 }
    $term = (FindId PaneHost).FindFirst('Descendants', [PropertyCondition]::new([AutomationElement]::ClassNameProperty, 'TermControl'))
    $bounds = $term.Current.BoundingRectangle; $resizes = $state.roots.t74.resizeCount

    SendAgentEvent status t77 @{status=@{app='codex'; state='blocked'; kind='permission'}}
    WaitNotice Codex 'Needs input: Permission' 'build logs' "$localHostName · Tools"
    SendCatalogEdit background-turn -NoWait # A newer remote Done cannot displace a prompt.
    WaitNotice Codex 'Needs input: Permission' 'build logs' "$localHostName · Tools" 1
    SendAgentEvent status t78 @{status=@{app='codex'; state='blocked'}}
    WaitNotice Codex 'Needs input' 'Codex' "$localHostName · Tools" 2 # Rejected terminal title falls back to the app, once.
    CheckCardPlacement
    if ($CheckFocus) { CheckTerminalFocus t74 }

    (Pattern DismissNotice ([InvokePattern]::Pattern)).Invoke()
    WaitNotice Codex 'Needs input: Permission' 'build logs' "$localHostName · Tools" 1
    if ($CheckFocus) { CheckTerminalFocus t74 }
    SendCatalogEdit agent-resumed -NoWait
    WaitNotice Pi 'Done' 'remote sibling' 'studio · Work'
    if (!$bounds.Equals($term.Current.BoundingRectangle) -or $state.roots.t74.resizeCount -ne $resizes) { throw 'A notice moved or resized the terminal' }
    if ($CheckFocus) {
        $state.roots.t74.expectInputByte = 13
        SendFixtureKey $root Enter
        [void](WaitFor 'uninterrupted keyboard input on the original channel' { $null -eq $state.roots.t74.expectInputByte })
    }

    $state.expectSeen = @{ route='core-studio/t76'; turn='8' }
    # The remote pane still has an attachment. This jump must mark it seen without another grant.
    (Pattern ActivateNotice ([InvokePattern]::Pattern)).Invoke()
    [void](WaitFor 'exact remote jump and seen write' { !$state.expectSeen -and !(FindId ActivateNotice) -and (PaneMatches core-studio/t76 $remoteWork['core-studio/t76']) })
    if ($CheckFocus) { CheckTerminalFocus core-studio/t76 }
    $toggle.Toggle()
    [void](WaitFor 'dismissed prompt is still unread in Agents' {
        (FindId AgentRow-session/core-local/t78).Current.Name -ceq "Needs input, Codex, $localHostName · Tools" -and (FindId AgentsMode).Current.Name -ceq 'Agents, 1 needs attention'
    })

    SendAgentEvent status studio/t74 @{status=@{app='pi'; state='blocked'}}
    WaitNotice Pi 'Needs input' 'remote twin' 'studio · Work'
    $state.holdAttach = $true
    AuthorizeAttach core-studio/t74
    (Find-TerminalItem (FindId TerminalTabs) $viewer.Id $remoteWork['core-studio/t74']).GetCurrentPattern([SelectionItemPattern]::Pattern).Select()
    [void](WaitFor 'alerting tab requested but not yet granted' { $state.roots['core-studio/t74'] -and !$state.holdAttach })
    $settings = OpenSettings -WaitForActivation
    $settingsHwnd = [IntPtr]$settings.Current.NativeWindowHandle
    WaitNotice Pi 'Needs input' 'remote twin' 'studio · Work'
    SendCatalogEdit grant-attach -NoWait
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
    # Keep the sidebar open beside a terminal area narrower than the normal card.
    $scale = [PorchlightChrome]::GetDpiForWindow($hwnd) / 96.0
    ResizeAcrossSidebarThreshold 520 540
    $toggle.Toggle()
    [void](WaitFor 'terminal area narrower than a full notice' { (FindId TerminalArea).Current.BoundingRectangle.Width -lt 344 * $scale })
    SendAgentEvent status studio/t76 @{status=@{app='pi'; state='blocked'; kind='question'}}
    WaitNotice Pi 'Needs input: Question' 'remote sibling' 'studio · Work'
    CheckCardPlacement
    $stale = Pattern ActivateNotice ([InvokePattern]::Pattern)
    SendAgentEvent status t75 @{status=@{app='pi'; state='blocked'}}
    WaitNotice Pi 'Needs input' 'π - ScopeJobs' "$localHostName · Personal" 1
    SendCatalogEdit agent-vanished -NoWait
    WaitNotice Pi 'Needs input' 'π - ScopeJobs' "$localHostName · Personal"
    $toggle.Toggle()
    [void](WaitFor 'hidden sidebar before invoking a stale card' { !(FindId MachineBrowser) })
    $stale.Invoke() # Event already captured for the remote card. It must not jump to the replacement.
    [void](WaitFor 'visible stale-target feedback without opening the sidebar or replacing the pane' {
        $message = FindId PaneStatus
        $message -and !$message.Current.IsOffscreen -and $message.Current.Name -ceq 'That terminal is no longer available.' -and
            $toggle.Current.ToggleState -eq 'Off' -and (PaneMatches t74 $localWork.t74)
    })
    (Pattern DismissPaneStatus ([InvokePattern]::Pattern)).Invoke()
    [void](WaitFor 'dismissed stale feedback leaves the pane, sidebar, and queued notice alone' {
        !(FindId PaneStatus) -and $toggle.Current.ToggleState -eq 'Off' -and (PaneMatches t74 $localWork.t74) -and
            (FindId NoticeTitle).Current.Name -ceq 'π - ScopeJobs'
    })
    SendAgentEvent labels t75 @{labels=@{'porchlight.space'='sp2'; 'porchlight.seen'='0'}}
    [void](WaitFor 'another client marking the prompt seen retracts the notice' { !(FindId ActivateNotice) })
    SendAgentEvent status t77 @{status=@{app='codex'; state='blocked'}}
    WaitNotice Codex 'Needs input' 'build logs' "$localHostName · Tools"
    $oldDismiss = Pattern DismissNotice ([InvokePattern]::Pattern)
    SendAgentEvent status t77 @{status=@{app='codex'; state='idle'}}
    WaitNotice Codex 'Done' 'build logs' "$localHostName · Tools"
    $oldDismiss.Invoke()
    SendAgentEvent status t78 @{status=@{app='pi'; state='blocked'}}
    WaitNotice Pi 'Needs input' 'test logs' "$localHostName · Tools" 1 # Old × did not dismiss the replacement Done.
    $toggle.Toggle()
    SendCatalogEdit disconnect -NoWait
    [void](WaitFor 'disconnect clears the notice and terminal area' { !(FindId ActivateNotice) -and !(FindId MachineBrowser).Current.IsEnabled })
}
