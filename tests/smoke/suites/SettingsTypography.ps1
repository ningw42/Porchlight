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
        if ($CheckFocus) { SendSettingsKey $settings 0x0d 0x1c } # Enter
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
    function QueryFeatures($prefix) {
        $edit = FindId TextBox $picker
        $edit.SetFocus()
        $edit.GetCurrentPattern([ValuePattern]::Pattern).SetValue($prefix)
    }
    function Suggestion($tag) {
        # The popup is a descendant of this Settings window, not necessarily of its picker.
        $row = FindId "FeatureSuggestion-$tag" $settings
        if ($row -and !$row.Current.IsOffscreen) { $row }
    }

    [void](WaitFor 'launch ss01 override and ligatures on' { (ChipsAre ss01) -and $switch.Current.ToggleState -eq 'On' -and !$reset.Current.IsEnabled })
    RemoveChip $picker ss01
    [void](WaitFor 'removed launch chip can be reset' { (ChipsAre @()) -and $reset.Current.IsEnabled })
    $switch.Toggle()
    [void](WaitFor 'disabling ligatures is independent of feature chips' { (ChipsAre @()) -and $switch.Current.ToggleState -eq 'Off' -and $reset.Current.IsEnabled })
    if ($CheckFocus) {
        $edit = FindId TextBox $picker
        $edit.SetFocus()
        [void](WaitFor 'feature suggestions open on deliberate focus' { $edit.Current.HasKeyboardFocus -and (VisibleSuggestions $settings) })
        SendSettingsKey $settings 0x1b 0x01 # Escape
        [void](WaitFor 'dismiss initial suggestions without committing a token' {
            $edit.Current.HasKeyboardFocus -and !(VisibleSuggestions $settings) -and (ChipsAre @())
        })
        SendSettingsKey $settings 0x43 0x2e # C
        [void](WaitFor 'typed c in feature editor' { $value.Current.Value -ceq 'c' -and (Suggestion case) })
        SendSettingsKey $settings 0x1b 0x01 # Escape
        [void](WaitFor 'one Escape closes suggestions without leaving the editor or changing its text' {
            $edit.Current.HasKeyboardFocus -and $value.Current.Value -ceq 'c' -and !(VisibleSuggestions $settings)
        })
        SendSettingsKey $settings 0x41 0x1e # A, without refocusing the editor
    } else { QueryFeatures 'ca' }
    [void](WaitFor 'ca offers case, not the grouped calt tag' { $value.Current.Value -ceq 'ca' -and (Suggestion case) -and !(Suggestion calt) })
    QueryFeatures 'm'
    [void](WaitFor 'previewed matches first; the other tags remain alphabetical and selectable' {
        $rows = @(foreach ($tag in 'mark','medi','mkmk') { Suggestion $tag })
        if ($rows.Count -ne 3) { return }
        $displayed = $rows | Sort-Object { $_.Current.BoundingRectangle.Top }
        $expected = $rows | Sort-Object { [int]($_.Current.HelpText -eq 'No matching sample found') }, { $_.Current.Name }
        ($displayed.Current.Name -join ',') -ceq ($expected.Current.Name -join ',')
    })
    QueryFeatures 'ss0'
    $row = WaitFor 'ss01 has a one-grapheme off/on example rather than a whole word' {
        $r = Suggestion ss01
        if ($r -and $r.Current.Name -ceq 'ss01' -and $r.Current.HelpText -cmatch '^Off and on: (.+)$' -and
            [Globalization.StringInfo]::ParseCombiningCharacters($Matches[1]).Length -eq 1) { $r }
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
    QueryFeatures 'ze'
    [void](WaitFor 'launch font offers zero again' { Suggestion zero })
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

function CheckIntenseTextStyle($settings, $text, $live, $address, $originalPane) {
    # Emit SGR 1;37, SGR 1;30, and non-intense SGR 33 spans into the live pane alongside the preview specimen.
    CursorProbe $address "`e[1;37mINTENSE_W`e[m `e[1;30mINTENSE_K`e[m `e[33mPLAIN_Y`e[m`r`n" '' 'to paint intense ANSI spans in the live pane'
    [void](WaitForTerminalText PaneHost $root 'INTENSE_W')

    # Verify all four modes update IntenseIsBright live on both preview (diff / └─) and live pane without altering git or replacing TermControl.
    # Catppuccin Macchiato COLORREFs (0xBBGGRR): white=#B8C0E0, brightWhite=#A5ADCB, black=#494D64, brightBlack=#5B6078, yellow=#EED49F.
    $macchiatoYellow = 0x9FD4EE
    $cases = @(
        @{ Style = 'Bright'; White = 0xCBADA5; Black = 0x78605B },
        @{ Style = 'None';   White = 0xE0C0B8; Black = 0x644D49 },
        @{ Style = 'Bold';   White = 0xE0C0B8; Black = 0x644D49 },
        @{ Style = 'Both';   White = 0xCBADA5; Black = 0x78605B },
        @{ Style = 'Bold';   White = 0xE0C0B8; Black = 0x644D49 }
    )
    if ((SelectedIntenseTextStyle $settings) -cne 'Bright') { throw 'Expected initial Intense text style to be Bright' }

    # While Settings configures a steady cursor, let the program request a blinking cursor before switching Intense text style:
    # intense-only edits must not emit a spurious cursor-blink reset.
    CheckLiveCursor $address Blinking Underscore -programBlinks
    foreach ($case in $cases) {
        SelectIntenseTextStyle $settings $case.Style
        $currentLive = WaitForTerminalText PaneHost $root 'INTENSE_W'
        if (!$originalPane.Equals($currentLive.DocumentRange.GetEnclosingElement())) {
            throw "Switching Intense text style to $($case.Style) replaced the active TermControl"
        }
        [void](WaitFor "preview and live IntenseIsBright colors for $($case.Style) under Macchiato" {
            (SelectedIntenseTextStyle $settings) -ceq $case.Style -and
                (TextSpanColor $text 'diff') -eq $case.White -and
                (TextSpanColor $text '└─') -eq $case.Black -and
                (TextSpanColor $text 'git') -eq $macchiatoYellow -and
                (TextSpanColor $currentLive 'INTENSE_W') -eq $case.White -and
                (TextSpanColor $currentLive 'INTENSE_K') -eq $case.Black -and
                (TextSpanColor $currentLive 'PLAIN_Y') -eq $macchiatoYellow
        })
        CheckLiveCursor $address Blinking Underscore
    }

    # Verify Catppuccin Latte (Light) preview └─ (1;30) shifts between black (#5C5F77 -> 0x775F5C) and brightBlack (#ACB0BE -> 0xBEB0AC).
    SelectSettingsPage $settings Appearance
    SelectColorMode $settings Light
    SelectSettingsPage $settings Terminal
    $lightText = WaitForTerminalText TerminalPreviewSample $settings $previewLines
    [void](WaitFor 'Latte normal black on preview └─ under Bold' {
        (TextSpanColor $lightText '└─') -eq 0x775F5C -and (TextSpanColor $lightText 'git') -eq 0x1D8EDF
    })
    SelectIntenseTextStyle $settings Both
    [void](WaitFor 'Latte brightBlack on preview └─ under Both' {
        (TextSpanColor $lightText '└─') -eq 0xBEB0AC -and (TextSpanColor $lightText 'git') -eq 0x1D8EDF
    })
    SelectIntenseTextStyle $settings Bold
    [void](WaitFor 'Latte normal black restored on preview └─ under Bold' {
        (TextSpanColor $lightText '└─') -eq 0x775F5C
    })
    # Return to Dark (Catppuccin Macchiato) and leave Intense text style at Bold (distinct from default Bright).
    SelectSettingsPage $settings Appearance
    SelectColorMode $settings Dark
    SelectSettingsPage $settings Terminal
    $returnedText = WaitForTerminalText TerminalPreviewSample $settings $previewLines
    [void](WaitFor 'Macchiato normal white on preview diff under Bold after returning to Dark' {
        (TextSpanColor $returnedText 'diff') -eq 0xE0C0B8 -and (TextSpanColor $returnedText 'git') -eq $macchiatoYellow
    })
    return $returnedText
}

function CheckLiveScrollbarCycle($settings, $liveText, $address) {
    $livePane = $liveText.DocumentRange.GetEnclosingElement()
    # Clear the initial top banner before emitting scrollback so 'Fixture t75' remains visible at the bottom.
    $scrollback = "`e[H`e[2J`e[3J`e[H" + ((1..80 | ForEach-Object { "Scrollback row $_`r`n" }) -join '') + "Fixture $address`r`n"
    CursorProbe $address $scrollback '' 'to populate live scrollback history'
    [void](WaitForScrollbarGutter $livePane $true 'live (initial Visible)' -requireScrollback)

    $visibleCols = WaitFor 'settled Visible column count' {
        $c = $state.columns; if ($c -gt 0) { $c }
    }

    # Cycle Visible -> Always -> Visible -> Hidden -> Visible -> Hidden -> Always on the original pane,
    # verifying native gutter toggling, scrollback retention, and 16-DIP column widening/restoration.
    SelectScrollbarVisibility $settings Always
    [void](WaitForScrollbarGutter $livePane $true 'live (Always)' -requireScrollback)
    if ($state.columns -ne $visibleCols) { throw "Expected Visible/Always column count $visibleCols, got $($state.columns)" }

    SelectScrollbarVisibility $settings Visible
    [void](WaitForScrollbarGutter $livePane $true 'live (Visible again)' -requireScrollback)

    SelectScrollbarVisibility $settings Hidden
    [void](WaitForScrollbarGutter $livePane $false 'live (Hidden)')
    [void](WaitFor "reclaimed 16-DIP gutter widens live grid beyond $visibleCols columns" { $state.columns -gt $visibleCols })

    SelectScrollbarVisibility $settings Visible
    [void](WaitForScrollbarGutter $livePane $true 'live (Hidden -> Visible preserves scrollback)' -requireScrollback)
    [void](WaitFor "Hidden -> Visible restores $visibleCols columns" { $state.columns -eq $visibleCols })

    SelectScrollbarVisibility $settings Hidden
    [void](WaitForScrollbarGutter $livePane $false 'live (Hidden before Always)')
    [void](WaitFor "Hidden again widens live grid beyond $visibleCols columns" { $state.columns -gt $visibleCols })

    SelectScrollbarVisibility $settings Always
    [void](WaitForScrollbarGutter $livePane $true 'live (Hidden -> Always)' -requireScrollback)
    [void](WaitFor "Hidden -> Always restores $visibleCols columns" { $state.columns -eq $visibleCols })
}

Invoke-SmokeFixture -FontArguments @('--face="Unavailable, Fixture", Cascadia Code, Consolas', '--ss01=1') -Test {
    SelectSpace core-local Personal $personal t75
    $live = WaitForTerminalText PaneHost $root 'Fixture t75'
    $originalPane = $live.DocumentRange.GetEnclosingElement()
    $launchFace = NativeFace $live
    $settings = OpenSettings
    # Use non-default preferences so a font edit or reset that reloads unrelated settings is observable.
    $modes = @(SegmentedItems (FindId ColorModePicker $settings))
    $modes[2].GetCurrentPattern([SelectionItemPattern]::Pattern).Select()
    ChooseScheme $settings Dark $darkSchemes 'Catppuccin Mocha' 'Catppuccin Macchiato'
    SelectSettingsPage $settings Terminal
    $text = WaitForTerminalText TerminalPreviewSample $settings $previewLines
    CheckFontPicker $settings $text $live
    CheckFontSize $settings $text $live
    CheckOpenTypePicker $settings
    SetSteadyCursor $settings Underscore
    CheckLiveCursor t75 Steady Underscore
    $text = CheckIntenseTextStyle $settings $text $live t75 $originalPane
    # The program overrides the configured steady underline AND OSC 4/10/11/12/17 colors.
    CursorProbe t75 "`e[5 q`e]4;1;rgb:12/34/56`a`e]10;rgb:ab/cd/ef`a`e]11;rgb:11/22/33`a`e]12;rgb:44/55/66`a`e]17;rgb:77/88/99`a" '' 'to choose a blinking bar and custom OSC 4/10/11/12/17 colors'
    CheckLiveCursor t75 Blinking Bar
    CheckProgramColors t75
    CheckLiveScrollbarCycle $settings $live t75
    CheckLiveCursor t75 Blinking Bar
    CheckProgramColors t75
    $ligatures = (FindId CodingLigaturesSwitch $settings).GetCurrentPattern([TogglePattern]::Pattern)
    foreach ($expected in 'On','Off') {
        $ligatures.Toggle()
        [void](WaitFor "ligatures $expected" { $ligatures.Current.ToggleState -eq $expected })
        CheckLiveCursor t75 Blinking Bar
        CheckProgramColors t75
    }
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
    CheckLiveCursor t75 Blinking Bar
    CheckProgramColors t75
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
            if ($h -gt 0 -and $h -ne $height -and $h -eq (TerminalRowHeight $text 'git')) { $h }
        }
        CloseSettings $settings
    }
    $state.catalogEdit.SetResult('retitle') # Require fresh traffic on the original peer after the repeated teardowns.
    $personal.t75 = 't75 · π - Porchlight'
    CheckScope core-local Personal $personal t75
    $mounted = WaitForTerminalText PaneHost $root 'Fixture t75'
    if (!$originalPane.Equals($mounted.DocumentRange.GetEnclosingElement()) -or $mounted.DocumentRange.GetText(-1).Contains($previewLines[0])) {
        throw 'Settings replaced the active terminal or replayed the specimen into its buffer'
    }
    CheckLiveCursor t75 Blinking Bar # No CLOSE/attach was authorized throughout these edits.
    CheckProgramColors t75

    SelectSpace core-local Unassigned $unassigned t77
    $next = WaitForTerminalText PaneHost $root 'Fixture t77'
    $nextPane = $next.DocumentRange.GetEnclosingElement()
    [void](WaitFor 'later mount uses the edited font face and cell height' { (NativeFace $next) -ceq $face -and (TerminalRowHeight $next 'Fixture') -eq $height })
    CheckColor t77 '4;1' '#ED8796' 'to mount the retained Macchiato palette'
    CheckLiveCursor t77 Steady Underscore # A fresh pane gets the saved steady underline, not t75's override.
    # Verify newly mounted pane inherits active IntenseTextStyle (Bold -> IntenseIsBright=false -> normal Macchiato white #B8C0E0).
    CursorProbe t77 "`e[1;37mFRESH_W`e[m`r`n" '' 'to paint intense white on newly mounted t77'
    [void](WaitFor 'newly mounted t77 honors active Bold (non-bright) intense text style' {
        (TextSpanColor $next 'FRESH_W') -eq 0xE0C0B8
    })
    # Verify newly mounted pane inherits active Always scrollbar visibility immediately on mount.
    CursorProbe t77 ("`e[H`e[2J`e[3J`e[H" + ((1..80 | ForEach-Object { "Scrollback t77 $_`r`n" }) -join '') + "Fixture t77`r`n") '' 'to populate t77 scrollback'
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
