using namespace System.Windows.Automation

. "$PSScriptRoot/../fixture/ToggleSidebarWithViewer.ps1"

# UIA bounds include the visible feet. Anchor both sides to the close button inside the same
# selected tab: this distinguishes aligning the fill from aligning the tip, without assuming theme colors.
function SelectedTabSides($label) {
    $item = Find-TerminalItem (FindId TerminalTabs) $viewer.Id $label
    if (!$item) { return }
    $close = $item.FindFirst('Descendants', [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::Button))
    $tab = $item.Current.BoundingRectangle; $glyph = $close.Current.BoundingRectangle
    if ($glyph -and !$glyph.IsEmpty -and !$tab.IsEmpty) {
        [pscustomobject]@{ Left=$glyph.Left - $tab.Left; Right=$tab.Right - $glyph.Right }
    }
}

Invoke-SmokeFixture -Test {
    [void](WaitFor 'full-height windowed caption buttons' { CaptionFits 40 })
    if ((FindId WindowLabel) -or (FindId ScopeLabel)) { throw 'Duplicate title or machine/space label in the title bar' }

    # The fixture starts in multi-tab Work, but --select and --browse do not select its first tab.
    if ($startupTerminal -cne 't74') { CommitTerminal $localWork t74 }
    [void](WaitFor 'selected first tab aligned with the workspace' { TabsInCaption $localWork.t74 })

    SelectSpace core-local Archive @{}
    [void](WaitFor 'draggable title bar above the open sidebar and the empty workspace' { TabsInCaption })
    # Check first-tab alignment with a strip that fits. WinUI adds scroll buttons before overflowing tabs.
    SelectSpace core-local Personal $personal t75
    # These headers round in opposite directions at 200% DPI. UIA includes the visible corner in the tab bounds.
    [void](WaitFor 'ScopeJobs tab corner at the workspace edge' { TabsInCaption $personal.t75 })

    $state.catalogEdit.SetResult('retitle')
    $personal.t75 = 't75 · π - Porchlight'
    CheckScope core-local Personal $personal t75
    [void](WaitFor 'same leading corner after the selected tab is retitled' { TabsInCaption $personal.t75 })

    $openSides = WaitFor 'selected tab outline with the sidebar open' { SelectedTabSides $personal.t75 }
    $toggleBounds = (FindId SidebarToggle).Current.BoundingRectangle
    ToggleSidebarWithViewer
    [void](WaitFor 'hidden sidebar with toggle unmoved' {
        $group = FindId MachineGroup-core-studio
        $toggle.Current.ToggleState -eq 'Off' -and (!$group -or $group.Current.IsOffscreen) -and
        $toggleBounds.Equals((FindId SidebarToggle).Current.BoundingRectangle) -and (TabsInCaption $personal.t75)
    })
    [void](WaitFor 'closing the sidebar restores only the 4-DIP left foot' {
        $sides = SelectedTabSides $personal.t75
        $scale = [PorchlightChrome]::GetDpiForWindow($hwnd) / 96.0
        $sides -and [Math]::Abs(($sides.Left - $openSides.Left) - 4 * $scale) -le 1 -and
            [Math]::Abs($sides.Right - $openSides.Right) -le 1
    })
    ToggleSidebarWithViewer
    [void](WaitFor 'visible sidebar with toggle unmoved' {
        $group = FindId MachineGroup-core-studio
        $toggle.Current.ToggleState -eq 'On' -and $group -and !$group.Current.IsOffscreen -and
        $toggleBounds.Equals((FindId SidebarToggle).Current.BoundingRectangle)
    })
    CheckScope core-local Personal $personal t75
    [void](WaitFor 'tabs in the caption row, to the right of the open sidebar' {
        $sidebar = (FindId MachineBrowser).Current.BoundingRectangle
        $tabs = (FindId TerminalTabs).Current.BoundingRectangle
        $sidebar -and $tabs -and !$sidebar.IsEmpty -and !$tabs.IsEmpty -and
        $sidebar.Width -gt 0 -and $tabs.Width -gt 0 -and $sidebar.Right -le $tabs.Left -and (TabsInCaption $personal.t75)
    })

    $window = $root.GetCurrentPattern([WindowPattern]::Pattern)
    foreach ($visualState in 'Maximized','Normal') {
        (Pattern Maximize ([InvokePattern]::Pattern)).Invoke()
        $height = if ($visualState -eq 'Maximized') { 32 } else { 40 }
        $action = if ($visualState -eq 'Maximized') { 'Restore' } else { 'Maximize' }
        [void](WaitFor "$visualState with a $height DIP caption and $action button" {
            $window.Current.WindowVisualState -eq $visualState -and (FindId Maximize).Current.Name -ceq $action -and
            (TabsInCaption $personal.t75) -and (CaptionFits $height)
        })
    }
    (Pattern Minimize ([InvokePattern]::Pattern)).Invoke()
    [void](WaitFor 'caption minimized the window' { $window.Current.WindowVisualState -eq 'Minimized' })
    $window.SetWindowVisualState('Normal')
    [void](WaitFor 'restored full-height caption buttons' { $window.Current.WindowVisualState -eq 'Normal' -and (CaptionFits 40) })
}

function CheckSidebarClearance($browser, $scale) {
    $view = $browser.Current.BoundingRectangle
    $frame = (FindId WorkspaceFrame).Current.BoundingRectangle
    $settings = (FindId SettingsButton).Current.BoundingRectangle
    if ($view.Right -gt (FindId TerminalTabs).Current.BoundingRectangle.Left -or
        [Math]::Abs($frame.Left - $view.Right - $scale) -gt 1) { throw "MachineBrowser must end at the sidebar's inner border: $view vs $frame" }
    if ([Math]::Abs($settings.Left - $view.Left - 16 * $scale) -gt 1) { throw "Expected a 16-DIP footer inset: Settings $settings, viewport $view" }

    # UIA may expose only the thin thumb (or nothing). Always test the expanded 12-DIP track plus its 1-DIP margins.
    $bar = (FindId VerticalScrollBar $browser).Current.BoundingRectangle
    $laneLeft = $view.Right - 14 * $scale
    $visible = $browser.FindAll('Descendants', [PropertyCondition]::new([AutomationElement]::IsOffscreenProperty, $false))
    if ('CreateSpaceButton' -notin $visible.Current.AutomationId) { throw 'Expected a visible machine header with a create button' }
    foreach ($control in $visible) {
        $info = $control.Current
        $id = $info.AutomationId
        $r = $info.BoundingRectangle
        if ($id -like 'MachineGroup-*') { # The expander includes its native chevron.
            if ([Math]::Abs($r.Left - $view.Left - 16 * $scale) -gt 1 -or [Math]::Abs($view.Right - $r.Right - 16 * $scale) -gt 1) {
                throw "Expected 16-DIP margins around ${id}: $r, viewport $view"
            }
        } elseif ($id -ne 'CreateSpaceButton' -and $id -notlike 'Spaces-*' -and $info.ControlType -ne [ControlType]::ListItem) { continue }
        if ($r.IsEmpty -or $r.Right -gt $laneLeft -or ($bar -and !$bar.IsEmpty -and $r.Right -ge $bar.Left)) {
            throw "Invalid bounds for '$($info.Name)': $r, expanded lane starts at $laneLeft, exposed scrollbar $bar"
        }
    }
}

function CheckGroupReflow($scale) {
    Add-Type -AssemblyName PresentationFramework
    $animations = [Windows.SystemParameters]::ClientAreaAnimation
    $local = FindId MachineGroup-core-local
    $next = FindId MachineGroup-core-extra
    $pattern = $local.GetCurrentPattern([ExpandCollapsePattern]::Pattern)
    $expandedTop = $next.Current.BoundingRectangle.Top
    foreach ($action in 'Collapse','Expand') {
        $positions = [Collections.Generic.List[double]]::new()
        $positions.Add($next.Current.BoundingRectangle.Top)
        $previousTop = $positions[0]
        $pattern.$action()
        # Observe the whole transition; don't assume any particular frame rate or easing curve.
        $clock = [Diagnostics.Stopwatch]::StartNew()
        do {
            $before = $next.Current.BoundingRectangle.Top
            $bottom = $local.Current.BoundingRectangle.Bottom
            $after = $next.Current.BoundingRectangle.Top
            if ($after -ne $positions[-1]) { $previousTop = $positions[-1] }
            # WinUI clips the growing peer's UIA bounds to the preceding composition frame.
            # Its reported edge + spacing must track the lower group within that frame, not
            # stay at either endpoint. Bracket non-atomic UIA reads as well.
            $edge = $bottom + 6 * $scale
            $earliest = if ($action -eq 'Expand') { $previousTop } else { $before }
            if ($edge -lt [Math]::Min($earliest, $after) - 1 -or $edge -gt [Math]::Max($earliest, $after) + 1) {
                throw "Wrong group spacing on ${action}: expected $edge between $earliest and $after"
            }
            $positions.Add($after)
            Start-Sleep -Milliseconds 5
        } while ($clock.Elapsed.TotalSeconds -lt 1)

        if ([Math]::Abs($positions[-1] - $local.Current.BoundingRectangle.Bottom - 6 * $scale) -gt 1) { throw "Wrong settled spacing on $action" }
        $steps = @($positions | Select-Object -Unique)
        $direction = if ($action -eq 'Expand') { 1 } else { -1 }
        if (($positions[-1] - $positions[0]) * $direction -le 1 -or ($action -eq 'Expand' -and $positions[-1] -ne $expandedTop)) {
            throw "Incorrect settled lower group position on ${action}: $steps"
        }
        for ($i = 1; $i -lt $positions.Count; $i++) {
            if (($positions[$i] - $positions[$i-1]) * $direction -lt 0) { throw "Lower group reversed on ${action}: $steps" }
        }
        if (($animations -and $steps.Count -lt 4) -or (!$animations -and $steps.Count -ne 2)) {
            throw "Unexpected lower group motion on $action (Windows animations: $animations): $steps"
        }
    }
}

Invoke-SmokeFixture -Instant -BeforeConnect { $state.supportsRun = $true } -Test {
    $scale = [PorchlightChrome]::GetDpiForWindow($hwnd) / 96.0
    CheckGroupReflow $scale
    foreach ($width in 920,480) {
        # The standard catalog overflows this height with Local expanded, but fits with it collapsed.
        [PorchlightChrome]::Resize($hwnd, $width * $scale, 410 * $scale)
        if ($width -eq 480) {
            [void](WaitFor 'auto-collapsed narrow sidebar' { $toggle.Current.ToggleState -eq 'Off' })
            $toggle.Toggle()
        }
        $browser = WaitFor 'visible machine browser' { $b = FindId MachineBrowser; if ($b -and !$b.Current.IsOffscreen) { $b } }
        $scroll = $browser.GetCurrentPattern([ScrollPattern]::Pattern)
        [void](WaitFor 'overflowing machine groups' { $scroll.Current.VerticallyScrollable })
        $scroll.SetScrollPercent([ScrollPattern]::NoScroll, 0)
        [void](WaitFor 'last studio space offscreen at the top' { $scroll.Current.VerticalScrollPercent -eq 0 -and (SpaceItem core-studio Work).Current.IsOffscreen })
        CheckSidebarClearance $browser $scale
        $local = FindId MachineGroup-core-local
        $expanded = $local.Current.BoundingRectangle
        $expander = $local.GetCurrentPattern([ExpandCollapsePattern]::Pattern)
        $expander.Collapse()
        [void](WaitFor 'collapsed Local with no vertical scrolling' { !$scroll.Current.VerticallyScrollable })
        $collapsed = $local.Current.BoundingRectangle
        if ($collapsed.Left -ne $expanded.Left -or $collapsed.Right -ne $expanded.Right) { throw 'Local shifted when the scrollbar disappeared' }
        $expander.Expand()
        [void](WaitFor 'vertical scrolling with Local fully expanded' { $scroll.Current.VerticallyScrollable -and $local.Current.BoundingRectangle.Height -eq $expanded.Height })
        $scroll.SetScrollPercent([ScrollPattern]::NoScroll, 100)
        $bottomItem = WaitFor 'last studio space visible at the bottom of the browser' {
            $item = SpaceItem core-studio Work
            if ($scroll.Current.VerticalScrollPercent -ge 99.9 -and $item -and !$item.Current.IsOffscreen -and
                [Windows.Rect]::Intersect($browser.Current.BoundingRectangle, $item.Current.BoundingRectangle).Height -gt 0) { $item }
        }
        CheckSidebarClearance $browser $scale
    }
    $lastSpace = $bottomItem.GetCurrentPattern([SelectionItemPattern]::Pattern)
    AuthorizeAttach core-studio/t74
    $lastSpace.Select()
    [void](WaitFor 'selected bottom space and attached its terminal' {
        $lastSpace.Current.IsSelected -and (PaneMatches core-studio/t74 $remoteWork['core-studio/t74'])
    })
}
