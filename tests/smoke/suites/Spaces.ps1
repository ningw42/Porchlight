using namespace System.Windows.Automation
Add-Type -AssemblyName System.Drawing.Common
if (!('HeaderIndicatorCapture' -as [type])) {
    Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class HeaderIndicatorCapture {
    [StructLayout(LayoutKind.Sequential)] public struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr dpi);
    [DllImport("user32")] public static extern bool ClientToScreen(IntPtr hwnd, ref Point point);
    [DllImport("user32")] public static extern bool GetClientRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32")] public static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
}
'@
}

function SampleHeaderIndicator($hwnd, $nameRect, $labelRect, $scale) {
    $dpi = [HeaderIndicatorCapture]::SetThreadDpiAwarenessContext([intptr](-4))
    try {
        $origin = [HeaderIndicatorCapture+Point]::new(); $client = [HeaderIndicatorCapture+Rect]::new()
        if (![HeaderIndicatorCapture]::ClientToScreen($hwnd, [ref]$origin) -or ![HeaderIndicatorCapture]::GetClientRect($hwnd, [ref]$client)) { return }
        $bottom = if ($labelRect) { $labelRect.Bottom } else { $nameRect.Bottom }
        $x = [int][Math]::Round($nameRect.Left - 26 * $scale - $origin.X)
        $y = [int][Math]::Round(($nameRect.Top + $bottom) / 2 - 8 * $scale - $origin.Y)
        $s = [int][Math]::Round(16 * $scale)
        if ($s -lt 12 -or $x -lt 0 -or $y -lt 0 -or $x + $s -gt $client.Right -or $y + $s -gt $client.Bottom) { return }
        $full = [Drawing.Bitmap]::new($client.Right, $client.Bottom)
        try {
            $g = [Drawing.Graphics]::FromImage($full)
            $dc = $g.GetHdc()
            try { if (![HeaderIndicatorCapture]::PrintWindow($hwnd, $dc, 3)) { return } }
            finally { $g.ReleaseHdc($dc); $g.Dispose() }
            $bg = $full.GetPixel($x, $y)
            $tlInk = 0; $trInk = 0; $topMax = 0; $topChroma = 0
            $chromaN = 0; $sumR = 0; $sumG = 0; $sumB = 0
            $cuMin = 2.0; $cuMax = -1.0; $clMin = 2.0; $clMax = -1.0
            $duMin = 2.0; $duMax = -1.0; $dlMin = 2.0; $dlMax = -1.0
            for ($py = 0; $py -lt $s; $py++) {
                $ny = ($py + 0.5) / $s
                for ($px = 0; $px -lt $s; $px++) {
                    $nx = ($px + 0.5) / $s
                    $c = $full.GetPixel($x + $px, $y + $py)
                    $d = [Math]::Abs($c.R - $bg.R) + [Math]::Abs($c.G - $bg.G) + [Math]::Abs($c.B - $bg.B)
                    $chroma = [Math]::Max($c.R, [Math]::Max($c.G, $c.B)) - [Math]::Min($c.R, [Math]::Min($c.G, $c.B))
                    if ($ny -ge 0.08 -and $ny -le 0.48) {
                        if ($d -gt $topMax) { $topMax = $d }
                        if ($chroma -gt $topChroma) { $topChroma = $chroma }
                    }
                    if ($ny -ge 0.08 -and $ny -le 0.32 -and $d -ge 60) {
                        if ($nx -ge 0.06 -and $nx -le 0.44) { $tlInk++ }
                        if ($nx -ge 0.56 -and $nx -le 0.94) { $trInk++ }
                    }
                    if ($nx -ge 0.50 -and $ny -ge 0.50) {
                        if ($chroma -ge 35) {
                            $chromaN++; $sumR += $c.R; $sumG += $c.G; $sumB += $c.B
                            if ($ny -ge 0.58 -and $ny -le 0.66) { if ($nx -lt $cuMin) { $cuMin = $nx }; if ($nx -gt $cuMax) { $cuMax = $nx } }
                            if ($ny -ge 0.85 -and $ny -le 0.97) { if ($nx -lt $clMin) { $clMin = $nx }; if ($nx -gt $clMax) { $clMax = $nx } }
                        }
                        if ($d -ge 180) {
                            if ($ny -ge 0.58 -and $ny -le 0.66) { if ($nx -lt $duMin) { $duMin = $nx }; if ($nx -gt $duMax) { $duMax = $nx } }
                            if ($ny -ge 0.85 -and $ny -le 0.97) { if ($nx -lt $dlMin) { $dlMin = $nx }; if ($nx -gt $dlMax) { $dlMax = $nx } }
                        }
                    }
                }
            }
            $uMin, $uMax, $lMin, $lMax = if ($chromaN -gt 0) { $cuMin, $cuMax, $clMin, $clMax } else { $duMin, $duMax, $dlMin, $dlMax }
            [pscustomobject]@{
                TopLeftInk=$tlInk; TopRightInk=$trInk; TopMax=$topMax; TopChroma=$topChroma; ChromaCount=$chromaN
                AvgR=$(if ($chromaN) { $sumR / $chromaN } else { 0 })
                AvgG=$(if ($chromaN) { $sumG / $chromaN } else { 0 })
                AvgB=$(if ($chromaN) { $sumB / $chromaN } else { 0 })
                UpperSpan=$(if ($uMax -gt $uMin) { $uMax - $uMin } else { 0 })
                LowerSpan=$(if ($lMax -gt $lMin) { $lMax - $lMin } else { 0 })
            }
        } finally { $full.Dispose() }
    } finally { [void][HeaderIndicatorCapture]::SetThreadDpiAwarenessContext($dpi) }
}

function IndicatorMatches($kind, $m, $rackPrimaryMax) {
    if (!$m) { return $false }
    switch ($kind) {
        'pc1'      { $m.TopLeftInk -gt 0 -and $m.TopRightInk -eq 0 -and $m.ChromaCount -eq 0 }
        'rack'     { $m.TopLeftInk -gt 0 -and $m.TopRightInk -gt 0 -and $m.ChromaCount -eq 0 }
        'caution'  {
            $dimmed = $m.TopChroma -ge 35 -or $m.TopMax -lt ($rackPrimaryMax * 0.70)
            $triangle = $m.UpperSpan -gt 0 -and $m.LowerSpan -gt ($m.UpperSpan * 1.6)
            $amber = $m.ChromaCount -eq 0 -or (($m.AvgR - $m.AvgB) -gt 20 -and (($m.AvgG - $m.AvgB) / ($m.AvgR - $m.AvgB)) -gt 0.35)
            $m.TopRightInk -gt 0 -and $dimmed -and $triangle -and $amber
        }
        'critical' {
            $dimmed = $m.TopChroma -ge 35 -or $m.TopMax -lt ($rackPrimaryMax * 0.70)
            $ratio = if ($m.UpperSpan -gt 0) { $m.LowerSpan / $m.UpperSpan } else { 0 }
            $circle = $ratio -ge 0.70 -and $ratio -le 1.35
            $red = $m.ChromaCount -eq 0 -or (($m.AvgR - $m.AvgG) -gt 35 -and (($m.AvgG - $m.AvgB) / [Math]::Max(1.0, ($m.AvgR - [Math]::Min($m.AvgG, $m.AvgB)))) -lt 0.25)
            $m.TopRightInk -gt 0 -and $dimmed -and $circle -and $red
        }
        default { throw "Unexpected indicator kind: $kind" }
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
    CheckNoAttachButtons; CheckLocalOrder
    $scale = [PorchlightChrome]::GetDpiForWindow($hwnd) / 96.0
    $ringCondition = [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::ProgressBar)
    $machineHeaders = @(
        @{ id='core-local';  name='Local';  expectedState='connected' }
        @{ id='core-studio'; name='studio'; expectedState='connected' }
        @{ id='core-extra';  name='extra';  expectedState='needs login' }
    ) + $extraMachines
    $nameLeft = $null; $rackPrimaryMax = 0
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
        $expectedIcon = switch ($m.expectedState) {
            'connected'  { if ($m.id -ceq 'core-local') { 'pc1' } else { 'rack' } }
            'connecting' { 'ring' }
            { $_ -in 'needs login','needs update' } { 'caution' }
            { $_ -in 'unreachable','unavailable' }  { 'critical' }
            default { throw "Unexpected expectedState: $($m.expectedState)" }
        }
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
        } else {
            if ($ring) { throw "Non-connecting machine $($m.id) must not expose a ProgressRing" }
            $sample = WaitFor "rendered $expectedIcon indicator for $($m.id)" {
                $n = FindId MachineName $group
                if (!$n -or $n.Current.IsOffscreen -or $n.Current.BoundingRectangle.IsEmpty) { return }
                $lRect = $null
                if (!$connected) {
                    $l = FindId StateLabel $group
                    if (!$l -or $l.Current.IsOffscreen -or $l.Current.BoundingRectangle.IsEmpty) { return }
                    $lRect = $l.Current.BoundingRectangle
                }
                $s = SampleHeaderIndicator $hwnd $n.Current.BoundingRectangle $lRect $scale
                if (IndicatorMatches $expectedIcon $s $rackPrimaryMax) { $s }
            }
            if ($expectedIcon -ceq 'rack') { $rackPrimaryMax = $sample.TopMax }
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
