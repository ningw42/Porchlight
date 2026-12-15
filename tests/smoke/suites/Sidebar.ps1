using namespace System.Windows.Automation

. "$PSScriptRoot/../fixture/ScreenPixels.ps1"
. "$PSScriptRoot/../fixture/ToggleSidebarWithViewer.ps1"

function MainWindowCaptionDragPoint {
    $scale = [PorchlightChrome]::GetDpiForWindow($hwnd) / 96.0
    $minRect = (FindId Minimize).Current.BoundingRectangle
    $titleRow = (FindId AppTitleBar).Current.BoundingRectangle
    [pscustomobject]@{
        X = [int]($minRect.Left - 16 * $scale)
        Y = [int]($titleRow.Top + $titleRow.Height / 2)
    }
}

function AssertRestoredMainWindowFrame([int]$expectedDpi, $expectedGeo = $null, [string]$stageLabel = 'restored MainWindow') {
    AssertRestoredExtendedFrame $hwnd $expectedDpi $expectedGeo $stageLabel { CaptionFits 40 }
}

function AssertMaximizedMainWindowOnMonitor($monitor, [string]$firstTabLabel, [string]$stageLabel) {
    $window = $root.GetCurrentPattern([WindowPattern]::Pattern)
    $capture = @{ Last = '<none>' }
    $settled = $null
    try {
        $settled = WaitFor "$stageLabel aligned to $($monitor.DeviceName) ($($monitor.ScalePct)% / $($monitor.Dpi) DPI)" {
            $geo = GetWindowFrameGeometry $hwnd
            $vs = $window.Current.WindowVisualState
            $maxName = (FindId Maximize).Current.Name
            if ($vs -ne 'Maximized' -or $maxName -cne 'Restore') {
                $capture.Last = "$(FormatWindowFrameGeometry $geo) visualState=$vs maxButton=$maxName"
                return
            }
            $titleRow = (FindId AppTitleBar).Current.BoundingRectangle
            $toggleRect = (FindId SidebarToggle).Current.BoundingRectangle
            $tabsEl = FindId TerminalTabs
            $tabsRect = if ($tabsEl) { $tabsEl.Current.BoundingRectangle }
            $tabItem = if ($tabsEl) { Find-TerminalItem $tabsEl $viewer.Id $firstTabLabel }
            $tabRect = if ($tabItem) { $tabItem.Current.BoundingRectangle }
            $frameRect = (FindId WorkspaceFrame).Current.BoundingRectangle
            $minRect = (FindId Minimize).Current.BoundingRectangle
            if (!$titleRow -or $titleRow.IsEmpty -or !$toggleRect -or $toggleRect.IsEmpty -or
                !$tabsRect -or $tabsRect.IsEmpty -or !$tabRect -or $tabRect.IsEmpty -or
                !$frameRect -or $frameRect.IsEmpty -or !$minRect -or $minRect.IsEmpty) {
                $capture.Last = "$(FormatWindowFrameGeometry $geo) [awaiting UIA layout]"
                return
            }
            $scale = $monitor.Dpi / 96.0
            $topY = $monitor.WorkArea.Top + 1
            $toggleHit = [PorchlightChrome]::Hit($hwnd, [int]($toggleRect.Left + $toggleRect.Width / 2), $topY)
            $tabHit = [PorchlightChrome]::Hit($hwnd, [int]($tabRect.Left + $tabRect.Width / 2), $topY)
            $open = $toggle.Current.ToggleState -eq 'On'
            $sidebarDragHit = if ($open) { [PorchlightChrome]::Hit($hwnd, [int](($toggleRect.Right + $tabsRect.Left) / 2), $topY) } else { 2 }
            $footerDragHit = [PorchlightChrome]::Hit($hwnd, [int]($minRect.Left - 12 * $scale), $topY)
            $roles = @{ Minimize = 8; Maximize = 9; Close = 20 }
            $buttonHitsOk = [PorchlightChrome]::HasMaximizeBox($hwnd)
            $buttonHits = [ordered]@{}
            foreach ($id in $roles.Keys) {
                $r = (FindId $id).Current.BoundingRectangle
                if (!$r -or $r.IsEmpty) { $buttonHitsOk = $false; break }
                $cx = [int]($r.Left + $r.Width / 2)
                $htTop = [PorchlightChrome]::Hit($hwnd, $cx, $topY)
                $htBottom = [PorchlightChrome]::Hit($hwnd, $cx, [int]($r.Bottom - 2 * $scale))
                $buttonHits[$id] = "$htTop/$htBottom"
                if ($htTop -ne $roles[$id] -or $htBottom -ne $roles[$id]) { $buttonHitsOk = $false }
            }
            $capture.Last = "$(FormatWindowFrameGeometry $geo) sidebarOpen=$open titleTop=$($titleRow.Top) titleH=$($titleRow.Height) " +
                "toggleTop=$($toggleRect.Top) tabTop=$($tabRect.Top) frameTop=$($frameRect.Top) " +
                "topHits=(toggle=$toggleHit,tab=$tabHit,sidebarDrag=$sidebarDragHit,footerDrag=$footerDragHit,buttons=$($buttonHits | ConvertTo-Json -Compress))"

            if (!$open) { return }

            if (!$geo.IsZoomed -or $geo.MonitorDevice -cne $monitor.DeviceName -or $geo.WindowDpi -ne $monitor.Dpi) { return }
            if ($geo.Client.Left -ne $monitor.WorkArea.Left -or $geo.Client.Top -ne $monitor.WorkArea.Top -or
                $geo.Client.Width -ne $monitor.WorkArea.Width -or $geo.Client.Height -ne $monitor.WorkArea.Height) { return }
            if ([Math]::Abs($titleRow.Top - $monitor.WorkArea.Top) -gt 1 -or
                [Math]::Abs($titleRow.Height - 32 * $scale) -gt 1.5 -or
                [Math]::Abs($frameRect.Top - $titleRow.Bottom) -gt 1 -or
                [Math]::Abs($toggleRect.Top - $monitor.WorkArea.Top) -gt 1 -or
                [Math]::Abs($tabRect.Top - $monitor.WorkArea.Top) -gt 1) { return }
            if ($toggleHit -ne 1 -or $tabHit -ne 1 -or $sidebarDragHit -ne 2 -or $footerDragHit -ne 2 -or !$buttonHitsOk) { return }
            if (!(CaptionFits 32) -or !(TabsInCaption $firstTabLabel)) { return }
            $geo
        }
    } catch {
        throw "$($_.Exception.Message) [$($capture.Last)]"
    }
    $scale = $monitor.Dpi / 96.0
    $minLeft = [int][Math]::Floor((FindId Minimize).Current.BoundingRectangle.Left)
    $spanRight = $minLeft - [int][Math]::Ceiling(8 * $scale)
    $spanLeft = $spanRight - [int][Math]::Ceiling(40 * $scale)
    AssertMaximizedTopRowContinuous $hwnd $spanLeft $spanRight $monitor.WorkArea.Top $stageLabel
    Write-Host "Verified $stageLabel : $(FormatWindowFrameGeometry $settled)"
    $settled
}

function EnsureOpenSidebarAndCaption([string]$firstTabLabel, [string]$stageLabel) {
    $state = @{ Toggled = $false }
    [void](WaitFor "$stageLabel with open sidebar and settled caption" {
        if ($toggle.Current.ToggleState -ne 'On') {
            if (!$state.Toggled) {
                $toggle.Toggle()
                $state.Toggled = $true
            }
            return
        }
        $state.Toggled = $false
        $browser = FindId MachineBrowser
        $browser -and !$browser.Current.IsOffscreen -and (TabsInCaption $firstTabLabel) -and (CaptionFits 40)
    })
}

function CheckMainWindowMixedDpiMaximize($window) {
    $monitors = @(GetDesktopMonitors)
    $initialGeo = AssertRestoredMainWindowFrame ([int][PorchlightChrome]::GetDpiForWindow($hwnd)) -stageLabel 'initial MainWindow'
    $homeMonitor = $monitors | Where-Object { $_.DeviceName -ceq $initialGeo.MonitorDevice } | Select-Object -First 1
    if (!$homeMonitor) { throw "Could not match MainWindow monitor $($initialGeo.MonitorDevice)" }

    # Maximize via caption button and restore via caption double-click on the home display.
    (Pattern Maximize ([InvokePattern]::Pattern)).Invoke()
    [void](AssertMaximizedMainWindowOnMonitor $homeMonitor $personal.t75 'MainWindow maximized on home display')
    $drag = MainWindowCaptionDragPoint
    [PorchlightChrome]::DoubleClickCaption($hwnd, $drag.X, $drag.Y)
    [void](WaitFor 'MainWindow restored via caption double-click on home display' {
        $window.Current.WindowVisualState -eq 'Normal' -and (FindId Maximize).Current.Name -ceq 'Maximize' -and (TabsInCaption $personal.t75)
    })
    [void](AssertRestoredMainWindowFrame $homeMonitor.Dpi $initialGeo 'MainWindow restored on home display')
    EnsureOpenSidebarAndCaption $personal.t75 'MainWindow restored on home display'

    $otherMonitor = $monitors | Where-Object { $_.Dpi -ne $homeMonitor.Dpi } | Select-Object -First 1
    if (!$otherMonitor) {
        Write-Host "Mixed-DPI MainWindow coverage unavailable: $($monitors.Count) display(s) all at $($homeMonitor.Dpi) DPI ($($homeMonitor.ScalePct)%). Single-DPI maximized alignment verified."
        return
    }

    Write-Host ("Testing MainWindow across mixed-DPI displays: home=$($homeMonitor.DeviceName)($($homeMonitor.ScalePct)%/$($homeMonitor.Dpi)dpi,work=$($homeMonitor.WorkArea.Left),$($homeMonitor.WorkArea.Top),$($homeMonitor.WorkArea.Width)x$($homeMonitor.WorkArea.Height)) " +
        "<-> other=$($otherMonitor.DeviceName)($($otherMonitor.ScalePct)%/$($otherMonitor.Dpi)dpi,work=$($otherMonitor.WorkArea.Left),$($otherMonitor.WorkArea.Top),$($otherMonitor.WorkArea.Width)x$($otherMonitor.WorkArea.Height))")

    # Direction 1: move restored home -> other, maximize via caption double-click, exercise tabs, and cycle restore/maximize.
    [void](MoveRestoredWindowToMonitor $hwnd $otherMonitor)
    $restoredOther = AssertRestoredMainWindowFrame $otherMonitor.Dpi -stageLabel 'MainWindow restored on secondary-DPI display'
    EnsureOpenSidebarAndCaption $personal.t75 'MainWindow on secondary-DPI display'

    $dragOther = MainWindowCaptionDragPoint
    [PorchlightChrome]::DoubleClickCaption($hwnd, $dragOther.X, $dragOther.Y)
    [void](AssertMaximizedMainWindowOnMonitor $otherMonitor $personal.t75 'MainWindow maximized on secondary-DPI display (double-click)')

    # Exercise tab switching while maximized on the secondary-DPI display.
    SelectSpace core-local Work $localWork t74
    CommitTerminal $localWork t76
    [void](AssertMaximizedMainWindowOnMonitor $otherMonitor $localWork.t74 'MainWindow maximized on secondary-DPI display after tab switch')
    SelectSpace core-local Personal $personal t75

    # Restore and re-maximize on the secondary-DPI display, confirming restored bounds stay intact.
    (Pattern Maximize ([InvokePattern]::Pattern)).Invoke()
    [void](WaitFor 'MainWindow restored on secondary-DPI display' {
        $window.Current.WindowVisualState -eq 'Normal' -and (FindId Maximize).Current.Name -ceq 'Maximize' -and (TabsInCaption $personal.t75)
    })
    [void](AssertRestoredMainWindowFrame $otherMonitor.Dpi $restoredOther 'MainWindow restored after cycle on secondary-DPI display')
    EnsureOpenSidebarAndCaption $personal.t75 'MainWindow restored after cycle on secondary-DPI display'
    (Pattern Maximize ([InvokePattern]::Pattern)).Invoke()
    [void](AssertMaximizedMainWindowOnMonitor $otherMonitor $personal.t75 'MainWindow re-maximized on secondary-DPI display')

    # Direction 2: restore via caption double-click, move other -> home, verify restored bounds, and re-maximize/restore on home.
    $dragMaxOther = MainWindowCaptionDragPoint
    [PorchlightChrome]::DoubleClickCaption($hwnd, $dragMaxOther.X, $dragMaxOther.Y)
    [void](WaitFor 'MainWindow restored via double-click before returning to home display' {
        $window.Current.WindowVisualState -eq 'Normal' -and (FindId Maximize).Current.Name -ceq 'Maximize'
    })
    [void](SetRestoredWindowBounds $hwnd $initialGeo.Window $homeMonitor.Dpi)
    [void](AssertRestoredMainWindowFrame $homeMonitor.Dpi $initialGeo 'MainWindow returned to home display')
    EnsureOpenSidebarAndCaption $personal.t75 'MainWindow returned to home display'

    (Pattern Maximize ([InvokePattern]::Pattern)).Invoke()
    [void](AssertMaximizedMainWindowOnMonitor $homeMonitor $personal.t75 'MainWindow re-maximized after returning to home display')
    (Pattern Maximize ([InvokePattern]::Pattern)).Invoke()
    [void](WaitFor 'MainWindow restored on home display after round-trip' {
        $window.Current.WindowVisualState -eq 'Normal' -and (FindId Maximize).Current.Name -ceq 'Maximize' -and (TabsInCaption $personal.t75)
    })
    [void](AssertRestoredMainWindowFrame $homeMonitor.Dpi $initialGeo 'MainWindow final restored geometry on home display')
    EnsureOpenSidebarAndCaption $personal.t75 'MainWindow final restored on home display'
}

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
    CheckMainWindowMixedDpiMaximize $window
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
    $gap = 6 * $scale
    foreach ($action in 'Collapse','Expand') {
        $positions = [Collections.Generic.List[double]]::new()
        $positions.Add($next.Current.BoundingRectangle.Top)
        $expanding = $action -eq 'Expand'
        $direction = if ($expanding) { 1 } else { -1 }
        $pattern.$action()
        # Observe the whole transition; don't assume any particular frame rate or easing curve.
        $clock = [Diagnostics.Stopwatch]::StartNew()
        do {
            # WinUI clips a growing peer’s UIA bounds to the preceding composition frame.
            # Bound that lag by recent samples; on collapse bracket the non-atomic UIA reads.
            $earliest = if ($expanding) { $positions[[Math]::Max(0, $positions.Count - 2)] } else { $next.Current.BoundingRectangle.Top }
            $bottom = $local.Current.BoundingRectangle.Bottom
            $after = $next.Current.BoundingRectangle.Top
            $edge = $bottom + $gap
            if ($edge -lt [Math]::Min($earliest, $after) - 1 -or $edge -gt [Math]::Max($earliest, $after) + 1) {
                throw "Wrong group spacing on ${action}: expected $edge between $earliest and $after"
            }
            $positions.Add($after)
            Start-Sleep -Milliseconds 16
        } while ($clock.Elapsed.TotalSeconds -lt 1)

        if ([Math]::Abs($positions[-1] - $local.Current.BoundingRectangle.Bottom - $gap) -gt 1) { throw "Wrong settled spacing on $action" }
        $steps = @($positions | Select-Object -Unique)
        if (($positions[-1] - $positions[0]) * $direction -le 1 -or ($expanding -and $positions[-1] -ne $expandedTop)) {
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
