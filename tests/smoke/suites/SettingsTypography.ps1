using namespace System.Windows.Automation

. "$PSScriptRoot/../fixture/SettingsWindow.ps1"
. "$PSScriptRoot/../fixture/TerminalProbes.ps1"

function CheckFontPicker($settings, $text, $live) {
    $picker = WaitFor 'terminal font picker' {
        $p = FindId TerminalFontPicker $settings
        if ($p -and $p.Current.IsEnabled -and !$p.Current.IsOffscreen) { $p }
    }
    $reset = WaitFor 'reset fonts button' { FindId ResetFontsButton $settings }
    $launchFont = NativeFace $live
    if ($launchFont -isnot [string] -or !$launchFont -or $launchFont -ceq 'Consolas') { throw "Unexpected native launch font: '$launchFont'" }
    $value = $picker.GetCurrentPattern([ValuePattern]::Pattern)
    if ($value.Current.Value -or $reset.Current.IsEnabled) { throw 'Expected an empty picker inheriting the launch fonts' }

    # The comma commits the name through the picker's own delimiter handling. No keyboard focus or injected keys.
    $value.SetValue('consolas,')
    $token = [PropertyCondition]::new([AutomationElement]::NameProperty, 'Consolas')
    [void](WaitFor 'Consolas token, preview and original live pane' {
        $reset.Current.IsEnabled -and $picker.FindFirst('Descendants', $token) -and
            (NativeFace $text) -ceq 'Consolas' -and (NativeFace $live) -ceq 'Consolas'
    })
    $reset.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    [void](WaitFor 'reset to inherited fonts' {
        !$reset.Current.IsEnabled -and !$value.Current.Value -and !$picker.FindFirst('Descendants', $token) -and
            (NativeFace $text) -ceq $launchFont -and (NativeFace $live) -ceq $launchFont
    })
}

function CheckFontSize($settings, $text, $live) {
    $size = WaitFor 'font size editor' { FindId TerminalFontSize $settings }
    $range = $size.GetCurrentPattern([RangeValuePattern]::Pattern)
    $up = FindId UpSpinButton $size
    if (!$up -or $up.Current.IsOffscreen -or $range.Current.Value -ne 14) { throw 'Expected an inline font size editor showing the launch size' }
    $launchHeight = WaitFor 'native preview cell height at 14 pt' { TerminalRowHeight $text 'git' }

    $edit = FindId InputBox $size
    $inputValue = $edit.GetCurrentPattern([ValuePattern]::Pattern)
    function CommitSizeText([string]$text) {
        $edit.SetFocus()
        $inputValue.SetValue($text)
        if ($CheckFocus) { SendFixtureKey $settings Enter }
        else { (FindId TerminalCategory $settings).SetFocus() }
    }
    CommitSizeText (12.5).ToString([cultureinfo]::CurrentCulture)
    $fractionalHeight = WaitFor "12.5 pt in editor and native cells shorter than $launchHeight px" {
        $h = TerminalRowHeight $text 'git'
        if ($range.Current.Value -eq 12.5 -and $h -gt 0 -and $h -lt $launchHeight -and (TerminalRowHeight $live 'Fixture') -eq $h) { $h }
    }
    $up.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    [void](WaitFor "one-point spin step to 13.5 pt and native cells taller than $fractionalHeight px" {
        $h = TerminalRowHeight $text 'git'
        $range.Current.Value -eq 13.5 -and $h -gt $fractionalHeight -and (TerminalRowHeight $live 'Fixture') -eq $h
    })
    CommitSizeText ''
    [void](WaitFor 'clearing restores the last valid size in the editor' { $range.Current.Value -eq 13.5 -and $inputValue.Current.Value })
}

function QueryFeatures($picker, $prefix) {
    $edit = FindId TextBox $picker
    # Focus opens the popup. Filter first so the unfiltered list can't satisfy the query.
    $edit.GetCurrentPattern([ValuePattern]::Pattern).SetValue($prefix)
    $edit.SetFocus()
}

function Suggestion($settings, $tag) {
    # The popup is a descendant of this Settings window, not necessarily of its picker.
    $row = FindId "FeatureSuggestion-$tag" $settings
    if ($row -and !$row.Current.IsOffscreen) { $row }
}

function ComparisonName($row) {
    # Invalidation removes the old specimen from the content view before the new draw.
    # The row's HelpText alone can already describe the new candidate.
    $comparison = @($row.FindAll('Descendants', [Automation]::ContentViewCondition) | Where-Object {
        $_.Current.Name -ceq 'Feature comparison unavailable' -or $_.Current.Name -cmatch ' off then on: '
    })
    if ($comparison.Count -eq 1 -and !$comparison[0].Current.IsOffscreen) { $comparison[0].Current.Name }
}

function RenderedSample($row) {
    if (!$row -or $row.Current.HelpText -cnotmatch '^Off and on: (.+)$') { return }
    $sample = $Matches[1]
    $expected = "$($row.Current.Name) off then on: $sample"
    if ((ComparisonName $row) -cin $expected,"$expected (italic)") { $sample }
}

function CheckComparisonsAndFindSs01($settings, $picker) {
    QueryFeatures $picker 'm'
    [void](WaitFor 'rendered examples before sampleless tags with the unavailable label, each group alphabetical' {
        $rows = @(foreach ($tag in 'mark','medi','mkmk') { Suggestion $settings $tag })
        if ($rows.Count -ne 3 -or $rows.Current.HelpText -cnotcontains 'No matching sample found') { return }
        foreach ($row in $rows) {
            if ($row.Current.HelpText -ceq 'No matching sample found') {
                if ((ComparisonName $row) -cne 'Feature comparison unavailable') { return }
            } elseif (!(RenderedSample $row)) { return }
        }
        $displayed = $rows | Sort-Object { $_.Current.BoundingRectangle.Top }
        $expected = $rows | Sort-Object { [int]($_.Current.HelpText -eq 'No matching sample found') }, { $_.Current.Name }
        ($displayed.Current.Name -join ',') -ceq ($expected.Current.Name -join ',')
    })
    QueryFeatures $picker 'ss0'
    WaitFor 'ss01 renders a one-grapheme off/on example rather than a whole word' {
        $r = Suggestion $settings ss01
        $sample = RenderedSample $r
        if ($sample -and $r.Current.Name -ceq 'ss01' -and [Globalization.StringInfo]::ParseCombiningCharacters($sample).Length -eq 1) { $r }
    }
}

function CheckThemedComparisons($settings) {
    $picker = FindId FeaturePicker $settings
    [void](CheckComparisonsAndFindSs01 $settings $picker)
    $picker.GetCurrentPattern([ValuePattern]::Pattern).SetValue('')
    (FindId TerminalCategory $settings).SetFocus()
}

function CheckOpenTypePicker($settings) {
    $picker = WaitFor 'visible OpenType feature picker' {
        $p = FindId FeaturePicker $settings; if ($p -and $p.Current.IsEnabled -and !$p.Current.IsOffscreen) { $p }
    }
    $value = $picker.GetCurrentPattern([ValuePattern]::Pattern)
    $ligatures = FindId CodingLigaturesSwitch $settings
    if ($ligatures.Current.Name -cne 'Ligatures') { throw 'Expected a switch named Ligatures' }
    $switch = $ligatures.GetCurrentPattern([TogglePattern]::Pattern)
    $reset = FindId ResetFeaturesButton $settings
    $listItem = [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::ListItem)
    $fixturePid = [PropertyCondition]::new([AutomationElement]::ProcessIdProperty, $viewer.Id)

    function ChipsAre([string[]]$expected) { TokensAre $picker $expected }

    [void](WaitFor 'launch ss01 override and ligatures on' { (ChipsAre ss01) -and $switch.Current.ToggleState -eq 'On' -and !$reset.Current.IsEnabled })
    RemoveChip $picker ss01
    [void](WaitFor 'removed launch chip can be reset' { (ChipsAre @()) -and $reset.Current.IsEnabled })
    $switch.Toggle()
    [void](WaitFor 'disabling ligatures is independent of feature chips' { (ChipsAre @()) -and $switch.Current.ToggleState -eq 'Off' -and $reset.Current.IsEnabled })
    if ($CheckFocus) {
        $edit = FindId TextBox $picker
        $edit.SetFocus()
        [void](WaitFor 'feature suggestions open on deliberate focus' { $edit.Current.HasKeyboardFocus -and (VisibleSuggestions $settings) })
        SendFixtureKey $settings Escape
        [void](WaitFor 'dismiss initial suggestions without committing a token' {
            $edit.Current.HasKeyboardFocus -and !(VisibleSuggestions $settings) -and (ChipsAre @())
        })
        SendFixtureKey $settings C
        [void](WaitFor 'typed c in feature editor' { $value.Current.Value -ceq 'c' -and (Suggestion $settings case) })
        SendFixtureKey $settings Escape
        [void](WaitFor 'one Escape closes suggestions without leaving the editor or changing its text' {
            $edit.Current.HasKeyboardFocus -and $value.Current.Value -ceq 'c' -and !(VisibleSuggestions $settings)
        })
        SendFixtureKey $settings A # Without refocusing the editor
    } else { QueryFeatures $picker 'ca' }
    [void](WaitFor 'ca offers case, not the grouped calt tag' {
        $value.Current.Value -ceq 'ca' -and (Suggestion $settings case) -and !(Suggestion $settings calt)
    })

    # Keep the popup open through reflow, then recycle its rows at the narrow width.
    $row = CheckComparisonsAndFindSs01 $settings $picker
    $wide = $row.Current.BoundingRectangle
    $handle = [IntPtr]$settings.Current.NativeWindowHandle
    $original = SaveWindowRect $handle
    $width = [int](460 * [PorchlightChrome]::GetDpiForWindow($handle) / 96)
    [void](SetRestoredWindowBounds $handle (NewScreenRect $original.X $original.Y $width $original.Height))
    [void](WaitFor 'ss01 comparison wraps in narrow Settings' {
        $r = Suggestion $settings ss01
        if (!$r) { return }
        $bounds = $r.Current.BoundingRectangle
        $bounds.Width -lt $wide.Width -and $bounds.Height -gt $wide.Height -and (RenderedSample $r)
    })
    [void](CheckComparisonsAndFindSs01 $settings $picker)
    [void](SetRestoredWindowBounds $handle $original)
    $row = WaitFor 'ss01 comparison at the restored width' {
        $r = Suggestion $settings ss01
        if ($r -and $r.Current.BoundingRectangle.Width -eq $wide.Width -and (RenderedSample $r)) { $r }
    }
    $walker = [TreeWalker]::new([AndCondition]::new($fixturePid, $listItem))
    $item = $walker.GetParent($row)
    if (!$item -or $item.Current.ProcessId -ne $viewer.Id) { throw 'Missing fixture ListViewItem for ss01' }
    # Invoke commits the suggestion; SelectionItem.Select can merely highlight the row.
    $item.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    [void](WaitFor 'invoked ss01 suggestion committed as a chip' { ChipsAre ss01 })
    $value.SetValue('zero,')
    [void](WaitFor 'typed individual tag added alongside ss01' { ChipsAre zero,ss01 })
    foreach ($invalid in 'ss01','zzzz','calt','liga','clig','dlig','hlig','rlig') {
        $value.SetValue("$invalid,")
        [void](WaitFor "reject '$invalid' without changing either control" { (ChipsAre zero,ss01) -and $switch.Current.ToggleState -eq 'Off' })
    }

    $fonts = FindId TerminalFontPicker $settings
    $family = $fonts.GetCurrentPattern([ValuePattern]::Pattern)
    $family.SetValue('Segoe MDL2 Assets,')
    [void](WaitFor 'icon font has no tags but keeps both chips editable' {
        $s = FindId FeatureStatus $settings
        $s -and $s.Current.Name -ceq 'No individual OpenType features found in Segoe MDL2 Assets.' -and
            $picker.Current.IsEnabled -and (ChipsAre zero,ss01) -and $switch.Current.ToggleState -eq 'Off'
    })
    $family.SetValue('Cascadia Code,')
    $added = [PropertyCondition]::new([AutomationElement]::NameProperty, 'Cascadia Code')
    [void](WaitFor 'fallback token committed' { $fonts.FindFirst('Children', [AndCondition]::new($listItem, $added)) })
    RemoveChip $picker zero
    [void](WaitFor 'remove chip even with no candidates' { ChipsAre ss01 })
    $value.SetValue('zero,')
    [void](WaitFor 'fallback font cannot supply zero' { ChipsAre ss01 })
    $fontReset = FindId ResetFontsButton $settings
    $fontReset.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    [void](WaitFor 'launch font list restored' { !$fontReset.Current.IsEnabled -and (ChipsAre ss01) })
    QueryFeatures $picker 'ze'
    [void](WaitFor 'launch font renders zero again' { RenderedSample (Suggestion $settings zero) })
    $value.SetValue('')
    [void](WaitFor 'edited chips survive restoring the launch font' { (ChipsAre ss01) -and $reset.Current.IsEnabled })
    # Close with both feature controls different from the explicit launch map. Reset them only after a reopen.
    RemoveChip $picker ss01
    [void](WaitFor 'launch chip removed' { ChipsAre @() })
    $value.SetValue('zero,')
    [void](WaitFor 'edited features ready to retain' { (ChipsAre zero) -and $switch.Current.ToggleState -eq 'Off' -and $reset.Current.IsEnabled })
}

function CheckRetainedSettings($settings, $text, $pt, $height, $face, $scrollbar = 'Visible', $intense = 'Bright') {
    [void](WaitFor "reopened Settings: ordered families, $pt pt, features, ligatures, $intense intense, steady Underscore, and $scrollbar scrollbar" {
        $options = @(SegmentedItems (FindId CursorShapePicker $settings))
        $options.Count -eq 5 -and $options[2].GetCurrentPattern([SelectionItemPattern]::Pattern).Current.IsSelected -and
            (FindId CursorBlinkSwitch $settings).GetCurrentPattern([TogglePattern]::Pattern).Current.ToggleState -eq 'Off' -and
            (FindId TerminalPreviewSample $settings).Current.HelpText -ceq 'Underscore cursor' -and
            (FindId TerminalFontSize $settings).GetCurrentPattern([RangeValuePattern]::Pattern).Current.Value -eq $pt -and
            (TokensAre (FindId TerminalFontPicker $settings) 'Consolas','Cascadia Code' -ordered) -and
            (TokensAre (FindId FeaturePicker $settings) zero) -and
            (FindId CodingLigaturesSwitch $settings).GetCurrentPattern([TogglePattern]::Pattern).Current.ToggleState -eq 'Off' -and
            (FindId ResetFontsButton $settings).Current.IsEnabled -and (FindId ResetFeaturesButton $settings).Current.IsEnabled -and
            (SelectedIntenseTextStyle $settings) -ceq $intense -and
            (SelectedScrollbarVisibility $settings) -ceq $scrollbar -and
            (NativeFace $text) -ceq $face -and (TerminalRowHeight $text 'git') -eq $height
    })
}

function CheckIntenseTextStyle($settings, $text, $address, $originalPane) {
    # Paint the preview's ANSI spans on the live pane, with plain SGR 37 as a control for intense white.
    CursorProbe $address "`e[33mgit`e[m `e[1;37mdiff`e[m `e[1;30m└─`e[m `e[1;36m0123456789`e[m `e[37mPLAIN_W`e[m`r`n" '' 'to paint the live color specimen'

    # Mocha foregrounds for the normal and bright ANSI slots.
    $normal = @{ White = '#A6ADC8'; Black = '#45475A'; Cyan = '#94E2D5' }
    $bright = @{ White = '#BAC2DE'; Black = '#585B70'; Cyan = '#6BD7CA' }
    if ((SelectedIntenseTextStyle $settings) -cne 'Bright') { throw 'Expected initial Intense text style to be Bright' }

    # While Settings configures a steady cursor, let the program request a blinking cursor before switching Intense text style:
    # intense-only edits must not emit a spurious cursor-blink reset.
    CheckLiveCursor $address Blinking Underscore -programBlinks
    foreach ($style in 'Bright','None','Bold','Both','Bold') {
        SelectIntenseTextStyle $settings $style
        $currentLive = WaitForTerminalText PaneHost $root 'PLAIN_W'
        if (!$originalPane.Equals($currentLive.DocumentRange.GetEnclosingElement())) {
            throw "Switching Intense text style to $style replaced the active TermControl"
        }
        $expected = if ($style -in 'Bright','Both') { $bright } else { $normal }
        foreach ($surface in @{ Preview = $text; Live = $currentLive }.GetEnumerator()) {
            [void](WaitFor "$($surface.Key) Mocha colors under $style" {
                (TextSpanColor $surface.Value 'diff') -ceq $expected.White -and
                    (TextSpanColor $surface.Value '└─') -ceq $expected.Black -and
                    (TextSpanColor $surface.Value '0123456789') -ceq $expected.Cyan -and
                    (TextSpanColor $surface.Value 'git') -ceq '#F9E2AF'
            })
        }
        [void](WaitFor "plain live white stays normal under $style" { (TextSpanColor $currentLive 'PLAIN_W') -ceq $normal.White })
        CheckLiveCursor $address Blinking Underscore
    }

    # Latte's black (#5C5F77) and brightBlack (#6C6F85) stay distinct on the light background.
    SelectSettingsPage $settings Appearance
    SelectColorMode $settings Light
    SelectSettingsPage $settings Terminal
    $lightText = WaitForTerminalText TerminalPreviewSample $settings $previewLines
    [void](WaitFor 'Latte normal black on preview └─ under Bold' {
        (TextSpanColor $lightText '└─') -ceq '#5C5F77' -and (TextSpanColor $lightText 'git') -ceq '#DF8E1D'
    })
    SelectIntenseTextStyle $settings Both
    [void](WaitFor 'Latte brightBlack on preview └─ under Both' {
        (TextSpanColor $lightText '└─') -ceq '#6C6F85' -and (TextSpanColor $lightText 'git') -ceq '#DF8E1D'
    })
    SelectIntenseTextStyle $settings Bold
    [void](WaitFor 'Latte normal black restored on preview └─ under Bold' {
        (TextSpanColor $lightText '└─') -ceq '#5C5F77'
    })
}

function SetProgramAppearance($address) {
    CursorProbe $address "`e[5 q`e]4;1;rgb:12/34/56`a`e]10;rgb:ab/cd/ef`a`e]11;rgb:11/22/33`a`e]12;rgb:44/55/66`a`e]17;rgb:77/88/99`a" '' 'to choose a blinking bar and custom OSC 4/10/11/12/17 colors'
}
function CheckReloadedAppearance($address) {
    # UpdateControlSettings restores the configured shape and palette, not the program's blink mode.
    CheckLiveCursor $address Blinking Underscore
    CheckColor $address '4;1' '#ED8796' 'to restore Macchiato ANSI red'
    CheckColor $address '10' '#CAD3F5' 'to restore Macchiato foreground'
    CheckColor $address '11' '#24273A' 'to restore Macchiato background'
    CheckColor $address '12' '#F4DBD6' 'to restore Macchiato cursor color'
    CheckColor $address '17' '#5B6078' 'to restore Macchiato selection color'
}

function PopulateLiveScrollback($address) {
    # Fill two screens on this attachment, leaving the fixture marker visible at the bottom.
    $rows = WaitFor "$address grid height" { if ($state.activeAddress -ceq $address) { $state.roots[$address].rows } }
    $history = "Scrollback`r`n" * (2 * $rows)
    CursorProbe $address "`e[H`e[2J`e[3J`e[H${history}Fixture $address`r`n" '' 'to populate live scrollback history'
}

function CheckLiveScrollbarCycle($settings, $liveText, $address) {
    $livePane = $liveText.DocumentRange.GetEnclosingElement()
    PopulateLiveScrollback $address
    $grid = $state.roots[$address]
    [void](WaitForScrollbarGutter $livePane $true 'live (initial Visible)' -requireScrollback)

    $visibleCols = WaitFor 'settled Visible column count' {
        $c = $grid.columns; if ($c -gt 0) { $c }
    }

    # Cycle Visible -> Always -> Visible -> Hidden -> Visible -> Hidden -> Always on the original pane,
    # verifying native gutter toggling, scrollback retention, and 16-DIP column widening/restoration.
    SelectScrollbarVisibility $settings Always
    [void](WaitForScrollbarGutter $livePane $true 'live (Always)' -requireScrollback)
    if ($grid.columns -ne $visibleCols) { throw "Expected Visible/Always column count $visibleCols, got $($grid.columns)" }

    SelectScrollbarVisibility $settings Visible
    [void](WaitForScrollbarGutter $livePane $true 'live (Visible again)' -requireScrollback)

    SelectScrollbarVisibility $settings Hidden
    [void](WaitForScrollbarGutter $livePane $false 'live (Hidden)')
    [void](WaitFor "reclaimed 16-DIP gutter widens live grid beyond $visibleCols columns" { $grid.columns -gt $visibleCols })

    SelectScrollbarVisibility $settings Visible
    [void](WaitForScrollbarGutter $livePane $true 'live (Hidden -> Visible preserves scrollback)' -requireScrollback)
    [void](WaitFor "Hidden -> Visible restores $visibleCols columns" { $grid.columns -eq $visibleCols })

    SelectScrollbarVisibility $settings Hidden
    [void](WaitForScrollbarGutter $livePane $false 'live (Hidden before Always)')
    [void](WaitFor "Hidden again widens live grid beyond $visibleCols columns" { $grid.columns -gt $visibleCols })

    SelectScrollbarVisibility $settings Always
    [void](WaitForScrollbarGutter $livePane $true 'live (Hidden -> Always)' -requireScrollback)
    [void](WaitFor "Hidden -> Always restores $visibleCols columns" { $grid.columns -eq $visibleCols })
}

Invoke-SmokeFixture -FontArguments @('--face="Unavailable, Fixture", Cascadia Code, Consolas', '--ss01=1') -Test {
    SelectSpace core-local Personal $personal t75
    $live = WaitForTerminalText PaneHost $root 'Fixture t75'
    $originalPane = $live.DocumentRange.GetEnclosingElement()
    $launchFace = NativeFace $live
    $settings = OpenSettings
    SelectColorMode $settings Dark
    SelectSettingsPage $settings Terminal
    $text = WaitForTerminalText TerminalPreviewSample $settings $previewLines
    CheckFontPicker $settings $text $live
    CheckFontSize $settings $text $live
    CheckOpenTypePicker $settings
    SetSteadyCursor $settings Underscore
    CheckLiveCursor t75 Steady Underscore
    CheckIntenseTextStyle $settings $text t75 $originalPane
    CheckThemedComparisons $settings

    # Leave a non-default dark scheme active for the remaining font and persistence checks.
    SelectSettingsPage $settings Appearance
    SelectColorMode $settings Dark
    ChooseScheme $settings Dark $darkSchemes 'Catppuccin Mocha' 'Catppuccin Macchiato'
    SelectSettingsPage $settings Terminal
    $text = WaitForTerminalText TerminalPreviewSample $settings $previewLines
    CheckThemedComparisons $settings
    [void](WaitFor 'Macchiato normal white on preview diff under Bold after returning to Dark' {
        (TextSpanColor $text 'diff') -ceq '#A5ADCB' -and (TextSpanColor $text 'git') -ceq '#EED49F'
    })
    SetProgramAppearance t75
    CheckLiveCursor t75 Blinking Bar
    CheckProgramColors t75
    CheckLiveScrollbarCycle $settings $live t75
    CheckReloadedAppearance t75
    $ligatures = (FindId CodingLigaturesSwitch $settings).GetCurrentPattern([TogglePattern]::Pattern)
    foreach ($expected in 'On','Off') {
        SetProgramAppearance t75
        $ligatures.Toggle()
        [void](WaitFor "ligatures $expected" { $ligatures.Current.ToggleState -eq $expected })
        CheckReloadedAppearance t75
    }
    SetProgramAppearance t75
    $fonts = FindId TerminalFontPicker $settings
    $family = $fonts.GetCurrentPattern([ValuePattern]::Pattern)
    $family.SetValue('Consolas,')
    [void](WaitFor 'edited primary family on the original pane' { (TokensAre $fonts Consolas) -and (NativeFace $live) -ceq 'Consolas' })
    $family.SetValue('Cascadia Code,')
    $face = WaitFor 'ordered fallback committed; both native terminals use the edited face' {
        $name = NativeFace $live
        if ((TokensAre $fonts 'Consolas','Cascadia Code' -ordered) -and $name -and $name -cne $launchFace -and $name -ceq (NativeFace $text)) { $name }
    }
    $pt = 13.5
    $height = WaitFor 'edited native height on both terminals' {
        $h = TerminalRowHeight $live 'Fixture'; if ($h -gt 0 -and $h -eq (TerminalRowHeight $text 'git')) { $h }
    }
    CheckReloadedAppearance t75
    SetProgramAppearance t75 # Closing and reopening Settings without edits must leave these intact.
    CloseSettings $settings
    foreach ($cycle in 1..6) {
        $settings = OpenSettings
        SelectSettingsPage $settings Terminal
        $text = WaitForTerminalText TerminalPreviewSample $settings $previewLines
        CheckRetainedSettings $settings $text $pt $height $face Always Bold
        if ($cycle -eq 1) { CheckLiveCursor t75 Blinking Bar; CheckProgramColors t75 } # Opening Settings is not an edit.
        $pt = if ($pt -eq 13.5) { 24 } else { 13.5 }
        (FindId TerminalFontSize $settings).GetCurrentPattern([RangeValuePattern]::Pattern).SetValue($pt)
        $height = WaitFor "fresh $pt pt edit in both native buffers before close $cycle" {
            $h = TerminalRowHeight $live 'Fixture'
            if ($h -gt 0 -and $h -ne $height -and $h -eq (TerminalRowHeight $text 'git') -and
                $state.roots.t75.cell -ceq (TerminalCellPixels $live 'Fixture')) { $h }
        }
        CloseSettings $settings
    }
    SendCatalogEdit retitle -NoWait # Require fresh traffic on the original peer after the repeated teardowns.
    $personal.t75 = 't75 · π - Porchlight'
    CheckScope core-local Personal $personal t75
    $mounted = WaitForTerminalText PaneHost $root 'Fixture t75'
    if (!$originalPane.Equals($mounted.DocumentRange.GetEnclosingElement()) -or $mounted.DocumentRange.GetText(-1).Contains($previewLines[0])) {
        throw 'Settings replaced the active terminal or replayed the specimen into its buffer'
    }
    CheckReloadedAppearance t75 # The size edits reloaded settings on the original attachment.

    SelectSpace core-local Tools $tools t77
    $next = WaitForTerminalText PaneHost $root 'Fixture t77'
    $nextPane = $next.DocumentRange.GetEnclosingElement()
    [void](WaitFor 'later mount uses the edited font face and cell height' { (NativeFace $next) -ceq $face -and (TerminalRowHeight $next 'Fixture') -eq $height })
    CheckColor t77 '4;1' '#ED8796' 'to mount the retained Macchiato palette'
    CheckLiveCursor t77 Steady Underscore # A fresh pane gets the saved steady underline, not t75's override.
    # Verify newly mounted pane inherits active IntenseTextStyle (Bold -> IntenseIsBright=false -> normal Macchiato white #A5ADCB).
    CursorProbe t77 "`e[1;37mFRESH_W`e[m`r`n" '' 'to paint intense white on newly mounted t77'
    [void](WaitFor 'newly mounted t77 honors active Bold (non-bright) intense text style' {
        (TextSpanColor $next 'FRESH_W') -ceq '#A5ADCB'
    })
    # Verify newly mounted pane inherits active Always scrollbar visibility immediately on mount.
    PopulateLiveScrollback t77
    $origMainForNext = SaveWindowRect $hwnd
    $sidebarWasOpenNext = $toggle.Current.ToggleState -eq 'On'
    PositionWindowAvoidCursor $hwnd ([int]$origMainForNext.Width) ([int]$origMainForNext.Height) Left
    try {
        [void](WaitForScrollbarVisual $nextPane $hwnd $true 'fresh pane t77 (Always)' -requireThumb)
    } finally {
        RestoreWindowNotTopMost $hwnd $origMainForNext
        if ($sidebarWasOpenNext -and $toggle.Current.ToggleState -ne 'On') {
            $toggle.Toggle()
            [void](WaitFor 'sidebar reopened after t77 scrollbar check' { SettingsButton })
        }
    }
    $settings = OpenSettings
    SelectSettingsPage $settings Terminal
    $text = WaitForTerminalText TerminalPreviewSample $settings $previewLines
    CheckRetainedSettings $settings $text $pt $height $face Always Bold
    CheckLiveCursor t77 Blinking Underscore -programBlinks
    (FindId ResetFontsButton $settings).GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    [void](WaitFor 'reset to original launch family list, without resetting feature edits' {
        !(FindId ResetFontsButton $settings).Current.IsEnabled -and (TokensAre (FindId TerminalFontPicker $settings) @()) -and
            (NativeFace $text) -ceq $launchFace -and (NativeFace $next) -ceq $launchFace -and
            (TokensAre (FindId FeaturePicker $settings) zero) -and (FindId ResetFeaturesButton $settings).Current.IsEnabled
    })
    (FindId ResetFeaturesButton $settings).GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    [void](WaitFor 'reset to original launch ss01 and ligatures, without resetting size or cursor' {
        (TokensAre (FindId FeaturePicker $settings) ss01) -and !(FindId ResetFeaturesButton $settings).Current.IsEnabled -and
            (FindId CodingLigaturesSwitch $settings).GetCurrentPattern([TogglePattern]::Pattern).Current.ToggleState -eq 'On' -and
            (FindId TerminalFontSize $settings).GetCurrentPattern([RangeValuePattern]::Pattern).Current.Value -eq $pt -and
            (FindId TerminalPreviewSample $settings).Current.HelpText -ceq 'Underscore cursor'
    })
    CheckLiveCursor t77 Blinking Underscore # Neither resetting fonts nor restoring launch feature overrides resets the program's mode.
    CloseSettings $settings
}
