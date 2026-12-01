using namespace System.Windows.Automation

function CheckHeaderVisualMapping {
    $appDir = Join-Path $PSScriptRoot '../../../src/Porchlight.App'
    [xml]$xaml = Get-Content -LiteralPath (Join-Path $appDir 'MachineSpaceGroup.xaml') -Raw
    $ns = [Xml.XmlNamespaceManager]::new($xaml.NameTable)
    $ns.AddNamespace('p', 'http://schemas.microsoft.com/winfx/2006/xaml/presentation')
    $ns.AddNamespace('x', 'http://schemas.microsoft.com/winfx/2006/xaml')
    $xNs = $ns.LookupNamespace('x')

    $indicator = $xaml.SelectSingleNode('//p:Grid[@x:Name="Indicator"]', $ns)
    if (!$indicator -or $indicator.Width -cne '16' -or $indicator.Height -cne '16') { throw 'Indicator slot must remain 16x16' }
    $byName = @{}
    foreach ($el in $indicator.ChildNodes | Where-Object NodeType -eq 'Element') {
        $name = $el.GetAttribute('Name', $xNs)
        if ($el.Visibility -cne 'Collapsed') { throw "Indicator element $name must default to Visibility=Collapsed" }
        $byName[$name] = $el
    }
    if ($byName.LocalIcon.LocalName -cne 'FontIcon' -or $byName.LocalIcon.Glyph -cne "`u{E977}" -or
        $byName.LocalIcon.Foreground -cne '{ThemeResource TextFillColorPrimaryBrush}') {
        throw 'LocalIcon must be PC1 (U+E977) in TextFillColorPrimaryBrush'
    }
    foreach ($k in 'RackTop','RackBottom') {
        if ($byName[$k].LocalName -cne 'PathIcon' -or $byName[$k].Foreground -cne '{ThemeResource TextFillColorPrimaryBrush}') {
            throw "$k must be a primary-brush PathIcon"
        }
    }
    foreach ($k in 'RackBottomCaution','RackBottomCritical') {
        if ($byName[$k].LocalName -cne 'PathIcon' -or $byName[$k].Foreground -cne '{ThemeResource TextFillColorDisabledBrush}') {
            throw "$k must be a disabled-brush PathIcon"
        }
    }
    if ($byName.CautionBadge.LocalName -cne 'PathIcon' -or $byName.CautionBadge.Foreground -cne '{ThemeResource SystemFillColorCautionBrush}' -or
        $byName.CautionBadge.Data -cnotmatch '\bH\s') {
        throw 'CautionBadge must be the caution triangle PathIcon in SystemFillColorCautionBrush'
    }
    if ($byName.CriticalBadge.LocalName -cne 'PathIcon' -or $byName.CriticalBadge.Foreground -cne '{ThemeResource SystemFillColorCriticalBrush}' -or
        $byName.CriticalBadge.Data -cnotmatch 'A\s+\S+\s+0\s+1\s+1\s+') {
        throw 'CriticalBadge must be the critical circle PathIcon in SystemFillColorCriticalBrush'
    }
    if ($byName.ConnectingRing.LocalName -cne 'ProgressRing' -or $byName.ConnectingRing.Width -cne '16' -or
        $byName.ConnectingRing.Height -cne '16' -or $byName.ConnectingRing.IsActive -cne 'False') {
        throw 'ConnectingRing must be an inactive 16x16 ProgressRing by default'
    }
    $machineNameNode = $xaml.SelectSingleNode('//p:TextBlock[@x:Name="MachineName"]', $ns)
    if (!$machineNameNode -or $machineNameNode.Foreground -cne '{ThemeResource TextFillColorPrimaryBrush}') {
        throw 'MachineName must default to TextFillColorPrimaryBrush'
    }

    $setters = @{}
    foreach ($vs in $xaml.SelectNodes('//p:VisualStateGroup[@x:Name="MachineStates"]/p:VisualState', $ns)) {
        $map = @{}
        foreach ($s in $vs.SelectNodes('p:VisualState.Setters/p:Setter', $ns)) { $map[$s.Target] = $s.Value }
        $setters[$vs.GetAttribute('Name', $xNs)] = $map
    }
    $expectedVisuals = @{
        ConnectedLocal  = @{ 'LocalIcon.Visibility'='Visible' }
        ConnectedRemote = @{ 'RackTop.Visibility'='Visible'; 'RackBottom.Visibility'='Visible' }
        Connecting      = @{ 'ConnectingRing.Visibility'='Visible'; 'ConnectingRing.IsActive'='True' }
        NeedsAttention  = @{ 'RackTop.Visibility'='Visible'; 'RackTop.Foreground'='{ThemeResource TextFillColorDisabledBrush}'; 'RackBottomCaution.Visibility'='Visible'; 'CautionBadge.Visibility'='Visible'; 'MachineName.Foreground'='{ThemeResource TextFillColorSecondaryBrush}' }
        Offline         = @{ 'RackTop.Visibility'='Visible'; 'RackTop.Foreground'='{ThemeResource TextFillColorDisabledBrush}'; 'RackBottomCritical.Visibility'='Visible'; 'CriticalBadge.Visibility'='Visible'; 'MachineName.Foreground'='{ThemeResource TextFillColorSecondaryBrush}' }
    }
    if ($setters.Count -ne $expectedVisuals.Count) { throw "Unexpected MachineStates count: $($setters.Count)" }
    foreach ($state in $expectedVisuals.Keys) {
        $actual = $setters[$state]; $want = $expectedVisuals[$state]
        if (!$actual -or $actual.Count -ne $want.Count) { throw "Unexpected setters on VisualState $state" }
        foreach ($k in $want.Keys) {
            if ($actual[$k] -cne $want[$k]) { throw "VisualState $state setter $k was '$($actual[$k])' (expected '$($want[$k])')" }
        }
    }

    $cs = Get-Content -LiteralPath (Join-Path $appDir 'MachineSpaceGroup.xaml.cs') -Raw
    foreach ($rule in @(
        '"connected"\s*=>\s*machine\.IsLocal\s*\?\s*nameof\(ConnectedLocal\)\s*:\s*nameof\(ConnectedRemote\)'
        '"connecting"\s*=>\s*nameof\(Connecting\)'
        '"needs_login"\s+or\s+"needs_update"\s*=>\s*nameof\(NeedsAttention\)'
        '_\s*=>\s*nameof\(Offline\)'
    )) {
        if ($cs -cnotmatch $rule) { throw "MachineSpaceGroup.xaml.cs state dispatch did not match: $rule" }
    }
}

function ExpandGroup($machine, $expanded) {
    $id = "MachineGroup-$machine"; $pattern = [ExpandCollapsePattern]::Pattern
    $target = if ($expanded) { 'Expanded' } else { 'Collapsed' }
    $p = Pattern $id $pattern
    if ($p.Current.ExpandCollapseState -ne $target) {
        if ($expanded) { $p.Expand() } else { $p.Collapse() }
    }
    [void](WaitFor "$id $target" { (FindId $id).GetCurrentPattern($pattern).Current.ExpandCollapseState -eq $target })
}
function IsExpanded($machine) {
    (Pattern "MachineGroup-$machine" ([ExpandCollapsePattern]::Pattern)).Current.ExpandCollapseState -eq 'Expanded'
}
function CheckLocalOrder {
    $items = (FindId Spaces-core-local).FindAll('Children', [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::ListItem))
    $names = ($items | ForEach-Object { $_.Current.Name }) -join ', '
    if ($names -cne 'Archive, Work, Personal, Unassigned') { throw "Wrong saved space order: $names" }
}
function CheckNoAttachButtons {
    foreach ($id in 'Attach','ConnectionButton','Disconnect') { if (FindId $id) { throw "Obsolete control: $id" } }
    foreach ($name in 'Attach','Disconnect') {
        if ($root.FindFirst('Descendants', [AndCondition]::new(
            [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::Button),
            [PropertyCondition]::new([AutomationElement]::NameProperty, $name)))) { throw "Obsolete button: $name" }
    }
}

function SpaceButton($machine) {
    $root.FindFirst('Descendants', [AndCondition]::new(
        [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::Button),
        [PropertyCondition]::new([AutomationElement]::NameProperty, "Create space on $machine")))
}
function CheckUnavailable($button) {
    if (!$button -or $button.Current.IsOffscreen) { return }
    if ($button.Current.IsEnabled) { throw "Unexpected available create button: $($button.Current.Name)" }
    # If UIA exposes the disabled button, try it without authorizing another terminal.run.
    $invoke = $null
    if ($button.TryGetCurrentPattern([InvokePattern]::Pattern, [ref]$invoke)) {
        try { $invoke.Invoke() } catch [ElementNotEnabledException] { }
    }
}
function CheckCreateBlocked {
    CheckUnavailable (FindId AddButton (FindId TerminalTabs))
    CheckUnavailable (SpaceButton Local)
    CheckUnavailable (SpaceButton studio)
}
function CheckViewerTabs($terminals, $address) {
    $label = $terminals[$address]
    [void](WaitFor "tabs and exact viewer $address" { (TabsMatch $terminals.Values $label) -and (PaneMatches $address $label) })
}
function CheckLateCreate($terminals, $address) {
    CheckViewerTabs $terminals $address # The event (actual or decoy) is visible; no handoff yet.
    CheckCreateBlocked
    # Withhold the other half past the real 10s deadline, not just until the first catalog repaint.
    Start-Sleep -Seconds 10
    [void](WaitFor 'delayed launch notice in the sidebar' {
        $s = FindId Status
        $s -and !$s.Current.IsOffscreen -and !$s.Current.BoundingRectangle.IsEmpty -and
            $s.Current.BoundingRectangle.Right -le (FindId WorkspaceFrame).Current.BoundingRectangle.Left -and
            $s.Current.Name -ceq 'Still waiting for the new shell. Check the machine before trying again.'
    })
    CheckViewerTabs $terminals $address
    CheckCreateBlocked
}

# Arm exactly one shell request before invoking the real control in this viewer.
function ClickCreate($machine, $id, $cwd, $space, [switch]$ackFirst) {
    $on = if ($machine -ceq 'studio') { 'core-studio' }
    $address = if ($on) { "$machine/$id" } else { $id }
    $route = if ($on) { "$on/$id" } else { $id }
    $button = if ($space) {
        WaitFor 'tab strip AddButton' { FindId AddButton (FindId TerminalTabs) }
    } else {
        WaitFor "Create space on $machine" { $b = SpaceButton $machine; if ($b -and $b.Current.IsEnabled) { $b } }
    }
    $state.runSpace = $null
    $state.expectRun = @{ on=$on; route=$route; address=$address; cwd=$cwd; space=$space; ackFirst=$ackFirst.IsPresent }
    $button.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    [void](WaitFor "terminal.run for $address" { $state.runSpace })
}

$extraMachines = @(
    @{ id='core-dialing';  name='dialing';  wire='connecting';   expectedState='connecting' }
    @{ id='core-outdated'; name='outdated'; wire='needs_update'; expectedState='needs update' }
    @{ id='core-offline';  name='offline';  wire='unreachable';  expectedState='unreachable' }
    @{ id='core-missing';  name='missing';  wire='unavailable';  expectedState='unavailable' }
)

Invoke-SmokeFixture -BeforeConnect {
    $state.supportsRun = $true
    $state.extraMachines = @($extraMachines | ForEach-Object { @{ id=$_.id; name=$_.name; state=$_.wire } })
} -Test {
    CheckNoAttachButtons; CheckLocalOrder; CheckHeaderVisualMapping
    $scale = [PorchlightChrome]::GetDpiForWindow($hwnd) / 96.0
    $ringCondition = [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::ProgressBar)
    $machineHeaders = @(
        @{ id='core-local';  name='Local';  expectedState='connected' }
        @{ id='core-studio'; name='studio'; expectedState='connected' }
        @{ id='core-extra';  name='extra';  expectedState='needs login' }
    ) + $extraMachines
    $nameLeft = $null
    foreach ($m in $machineHeaders) {
        if (!(IsExpanded $m.id)) { throw "Machine $($m.id) must start expanded" }
        $group = WaitFor "MachineGroup-$($m.id)" { FindId "MachineGroup-$($m.id)" }
        $expectedAccessible = "$($m.name), $($m.expectedState)"
        if ($group.Current.Name -cne $expectedAccessible) {
            throw "Unexpected accessible machine header for $($m.id): '$($group.Current.Name)' (expected '$expectedAccessible')"
        }
        $group.GetCurrentPattern([ScrollItemPattern]::Pattern).ScrollIntoView()
        $connected = $m.expectedState -ceq 'connected'
        $connecting = $m.expectedState -ceq 'connecting'
        $label = FindId StateLabel $group
        if ($connected) {
            if ($label) { throw "Connected machine $($m.id) should not have a state caption" }
        } else {
            if (!$label -or $label.Current.Name -cne $m.expectedState) {
                throw "Missing or wrong state caption for $($m.id): '$($label.Current.Name)'"
            }
            CheckUnavailable (SpaceButton $m.name) # non-connected: no launch armed in the peer
        }
        $machineName = WaitFor "visible MachineName for $($m.id)" {
            $n = FindId MachineName $group
            if ($n -and !$n.Current.IsOffscreen -and !$n.Current.BoundingRectangle.IsEmpty) { $n }
        }
        if ($null -eq $nameLeft) { $nameLeft = $machineName.Current.BoundingRectangle.Left }
        elseif ([Math]::Abs($machineName.Current.BoundingRectangle.Left - $nameLeft) -gt 1) {
            throw "MachineName horizontal shift on $($m.id): $($machineName.Current.BoundingRectangle.Left) vs $nameLeft"
        }
        $ring = $group.FindFirst('Descendants', $ringCondition)
        if ($connecting) {
            if (!$ring -or $ring.Current.IsOffscreen) { throw "Connecting machine $($m.id) must show native ProgressRing" }
            $bounds = $ring.Current.BoundingRectangle
            if ([Math]::Abs($bounds.Width / $scale - 16) -gt 1 -or [Math]::Abs($bounds.Height / $scale - 16) -gt 1) {
                throw "ProgressRing must be 16x16 DIPs, got $([Math]::Round($bounds.Width / $scale, 1))x$([Math]::Round($bounds.Height / $scale, 1))"
            }
        } elseif ($ring) {
            throw "Non-connecting machine $($m.id) must not expose a ProgressRing"
        }
    }
    (Pattern 'MachineGroup-core-local' ([ScrollItemPattern]::Pattern)).ScrollIntoView()
    ExpandGroup core-extra $false
    foreach ($expanded in $false,$true) {
        ExpandGroup core-studio $expanded; CheckScope core-local Work $localWork $startupTerminal
    }

    SelectSpace core-studio Work $remoteWork core-studio/t74
    CommitTerminal $remoteWork core-studio/t76
    # The local startup choice is independent of studio's t76. Browse left no remembered tab.
    SelectSpace core-local Work $localWork ($startupTerminal ?? 't74')
    if ($startupTerminal -ceq 't76') { CommitTerminal $localWork t74 }
    $localWork.t74 = 't74 · local twin · Git Changes'; $localWork.t73 = 't73 · new sibling'
    $state.catalogEdit.SetResult('insert')
    CheckScope core-local Work $localWork t74 # Inserted t73 and renamed t74; no new viewer.
    $strip = FindId TerminalTabs
    $saved = (Find-TerminalItem $strip $viewer.Id $localWork.t74).Current.BoundingRectangle
    $unplaced = (Find-TerminalItem $strip $viewer.Id $localWork.t73).Current.BoundingRectangle
    if ($saved.Left -ge $unplaced.Left) { throw 'Saved t74 must precede label-only t73' }
    if (IsExpanded core-extra) { throw 'Catalog update reset machine expansion' }
    CheckLocalOrder
    CommitTerminal $localWork t76
    CommitTerminal $localWork t74
    CheckNoAttachButtons

    # Remember non-first tabs independently, including the null space ID and two cores with identical sp1/t74/t76 IDs.
    SelectSpace core-local Unassigned $unassigned t77
    CommitTerminal $unassigned t78
    SelectSpace core-local Work $localWork t74 -focusSettings:$CheckFocus
    SelectSpace core-local Unassigned $unassigned t78
    SelectSpace core-local Archive @{} # The active viewer must detach, without attaching a neighbor.
    SelectSpace core-studio Work $remoteWork core-studio/t76
    SelectSpace core-local Work $localWork t74
    CommitTerminal $localWork t76
    SelectSpace core-studio Work $remoteWork core-studio/t76 # Same terminal ID, different viewer/route.

    $state.catalogEdit.SetResult('finish-hidden')
    CheckScope core-studio 'Renamed Work' $remoteWork core-studio/t76 # Same viewer through the sidebar rename.
    # Drop finished t76 and use the first saved tab, t74 (not the label-only t73).
    $localWork.Remove('t76'); $localWork.t74 = 't74 · local twin · pwsh'
    SelectSpace core-local Work $localWork t74
    SelectSpace core-studio 'Renamed Work' $remoteWork core-studio/t76
    CommitTerminal $remoteWork core-studio/t74

    # Ack first: local t73 already exists in sp1 and a different studio tab appears in sp1.
    # Neither is the returned studio/t73; do not even detach the current viewer yet.
    ClickCreate studio t73 '/work/sibling' sp1 -ackFirst
    $remoteWork['core-studio/t83'] = 'studio/t83 · other shell'
    CheckLateCreate $remoteWork core-studio/t74

    # Choose another tab before the exact event. Its arrival must refresh the strip but never close t76.
    $label = $remoteWork['core-studio/t76']
    $pick = Find-TerminalItem (FindId TerminalTabs) $viewer.Id $label
    AuthorizeAttach core-studio/t76
    $pick.GetCurrentPattern([SelectionItemPattern]::Pattern).Select()
    CheckViewerTabs $remoteWork core-studio/t76
    CheckCreateBlocked # The new selection revokes the handoff, not the outstanding launch.
    if ($CheckFocus) {
        $settings = FindId SettingsButton; $settings.SetFocus()
        [void](WaitFor 'Settings focus before late confirmation' { $settings.Current.HasKeyboardFocus })
    }
    $state.catalogEdit.SetResult('confirm-after-navigation')
    # Fence on the launch completing, not just the earlier UI selection of t76.
    [void](WaitFor 'creation unblocked after the exact event' { (SpaceButton Local).Current.IsEnabled })
    $remoteWork['core-studio/t73'] = 'studio/t73 · fixture shell'
    CheckScope core-studio 'Renamed Work' $remoteWork core-studio/t76
    $strip = FindId TerminalTabs
    # Clipped WinUI headers can have empty bounds. Check their actual strip order, not coordinates.
    $order = $strip.FindAll('Descendants', [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::TabItem)) |
        ForEach-Object { $_.Current.AutomationId }
    if (($order -join ',') -cne 'TerminalTab-studio/t74,TerminalTab-studio/t76,TerminalTab-studio/t83,TerminalTab-studio/t73') {
        throw "New shell did not append after the unplaced tab: $($order -join ', ')"
    }
    if ($CheckFocus -and !$settings.Current.HasKeyboardFocus) { throw 'Late create took focus from Settings' }

    # Event first: a new sidebar space can appear before the run acknowledgement, without selecting it.
    $localDraft = @{ t81='t81 · fixture shell' }
    ClickCreate Local t81 'C:/fixture/Local Draft'
    [void](WaitFor 'local space named for its first pane cwd' { SpaceItem core-local 'Local Draft' })
    CheckScope core-studio 'Renamed Work' $remoteWork core-studio/t76
    $state.catalogEdit.SetResult('confirm-create')
    CheckScope core-local 'Local Draft' $localDraft t81

    # Event first, late ack, no navigation: add a tab without reopening its collapsed machine.
    ExpandGroup core-local $false
    ClickCreate Local t82 'C:/fixture/second pane' $state.runSpace
    $localDraft.t82 = 't82 · fixture shell'
    CheckLateCreate $localDraft t81
    $state.catalogEdit.SetResult('confirm-create')
    CheckViewerTabs $localDraft t82
    if (IsExpanded core-local) { throw 'Adding a tab reopened its collapsed machine' }
    ExpandGroup core-local $true

    # Click the collapsed studio header while the local twin is active. Only studio/t82 may attach.
    ExpandGroup core-studio $false
    ClickCreate studio t82 '/work/Studio Draft'
    CheckScope core-local 'Local Draft' $localDraft t82
    $state.catalogEdit.SetResult('confirm-create')
    CheckScope core-studio 'Studio Draft' @{'core-studio/t82'='studio/t82 · fixture shell'} core-studio/t82
    if (!(IsExpanded core-studio) -or (SpaceItem core-local 'Studio Draft') -or (SpaceItem core-studio 'Local Draft')) {
        throw 'Created spaces must appear only under their own expanded machine'
    }
}
