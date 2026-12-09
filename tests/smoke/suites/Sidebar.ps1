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

function CheckSidebarClearance($browser, $machine, $space) {
    $view = $browser.Current.BoundingRectangle
    $frame = (FindId WorkspaceFrame).Current.BoundingRectangle
    $group = FindId "MachineGroup-$machine" $browser
    $header = $group.Current.BoundingRectangle # Includes the native expander chevron.
    $settings = (FindId SettingsButton).Current.BoundingRectangle
    $scale = [PorchlightChrome]::GetDpiForWindow($hwnd) / 96.0
    if ($view.Right -gt (FindId TerminalTabs).Current.BoundingRectangle.Left -or
        [Math]::Abs($frame.Left - $view.Right - $scale) -gt 1) { throw "MachineBrowser must end at the sidebar's inner border: $view vs $frame" }
    if ([Math]::Abs($header.Left - $view.Left - 16 * $scale) -gt 1 -or
        [Math]::Abs($view.Right - $header.Right - 16 * $scale) -gt 1 -or
        [Math]::Abs($settings.Left - $header.Left) -gt 1) { throw "Expected 16-DIP sidebar margins: group $header, viewport $view, Settings $settings" }

    # UIA may expose only the thin thumb (or nothing). Always test the expanded 12-DIP track plus its 1-DIP margins.
    $bar = (FindId VerticalScrollBar $browser).Current.BoundingRectangle
    $laneLeft = $view.Right - 14 * $scale
    foreach ($control in $group, (FindId CreateSpaceButton $group), (FindId "Spaces-$machine" $group), (SpaceItem $machine $space)) {
        $r = $control.Current.BoundingRectangle
        if (!$r -or $r.IsEmpty -or $r.Right -gt $laneLeft -or ($bar -and !$bar.IsEmpty -and $r.Right -ge $bar.Left)) {
            throw "Missing or overlapping sidebar control '$($control.Current.Name)': $r, expanded lane starts at $laneLeft, exposed scrollbar $bar"
        }
    }
}

Invoke-SmokeFixture -Instant -BeforeConnect { $state.supportsRun = $true } -Test {
    $scale = [PorchlightChrome]::GetDpiForWindow($hwnd) / 96.0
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
        [void](WaitFor 'top of the machine browser' { $scroll.Current.VerticalScrollPercent -eq 0 })
        CheckSidebarClearance $browser core-local Archive
        $local = FindId MachineGroup-core-local
        $expanded = $local.Current.BoundingRectangle
        $expander = $local.GetCurrentPattern([ExpandCollapsePattern]::Pattern)
        $expander.Collapse()
        [void](WaitFor 'collapsed Local with no vertical scrolling' { !$scroll.Current.VerticallyScrollable })
        $collapsed = $local.Current.BoundingRectangle
        if ($collapsed.Left -ne $expanded.Left -or $collapsed.Right -ne $expanded.Right) { throw 'Local shifted when the scrollbar disappeared' }
        $expander.Expand()
        [void](WaitFor 'vertical scrolling after expanding Local' { $scroll.Current.VerticallyScrollable })
        $scroll.SetScrollPercent([ScrollPattern]::NoScroll, 100)
        [void](WaitFor 'last studio space at the bottom of the browser' {
            $scroll.Current.VerticalScrollPercent -ge 99.9 -and !(SpaceItem core-studio Work).Current.BoundingRectangle.IsEmpty
        })
        CheckSidebarClearance $browser core-studio Work
    }
    $lastSpace = SpacePattern core-studio Work
    AuthorizeAttach core-studio/t74
    $lastSpace.Select()
    [void](WaitFor 'selected bottom space and attached its terminal' {
        $lastSpace.Current.IsSelected -and (PaneMatches core-studio/t74 $remoteWork['core-studio/t74'])
    })
}
