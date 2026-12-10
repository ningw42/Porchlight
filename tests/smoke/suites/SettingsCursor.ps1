using namespace System.Windows.Automation

. "$PSScriptRoot/../fixture/SettingsWindow.ps1"
. "$PSScriptRoot/../fixture/TerminalProbes.ps1"

Invoke-SmokeFixture -BeforeConnect {
    $settings = OpenSettings # The fake peer has not even read the gateway hello.
    SelectSettingsPage $settings Terminal
    [void](WaitForTerminalText TerminalPreviewSample $settings $previewLines)
    [void](WaitFor 'initial blinking Vintage cursor' {
        (SegmentedItems (FindId CursorShapePicker $settings))[0].GetCurrentPattern([SelectionItemPattern]::Pattern).Current.IsSelected -and
            (FindId CursorBlinkSwitch $settings).GetCurrentPattern([TogglePattern]::Pattern).Current.ToggleState -eq 'On' -and
            (FindId TerminalPreviewSample $settings).Current.HelpText -ceq 'Blinking Vintage cursor'
    })
    # Edit with no pane or gateway session: the next attachment must use these choices.
    SetSteadyCursor $settings Bar
    SelectSettingsPage $settings Appearance
    SelectSettingsPage $settings Terminal
    [void](WaitForTerminalText TerminalPreviewSample $settings $previewLines)
    [void](WaitFor 'steady Bar cursor after returning to Terminal' { (FindId TerminalPreviewSample $settings).Current.HelpText -ceq 'Bar cursor' })
    CloseSettings $settings
} -Test {
    SelectSpace core-local Personal $personal t75
    CheckLiveCursor t75 Steady Bar # Edited before any connection existed.
    $settings = OpenSettings
    SelectSettingsPage $settings Terminal
    [void](WaitForTerminalText TerminalPreviewSample $settings $previewLines)

    $options = @(SegmentedItems (FindId CursorShapePicker $settings))
    if (($options.Current.Name -join ',') -cne 'Vintage,Bar,Underscore,FilledBox,EmptyBox') { throw 'Unexpected cursor options or order' }
    foreach ($item in $options) {
        if ($item.FindFirst('Descendants', [PropertyCondition]::new([AutomationElement]::IsTextPatternAvailableProperty, $true))) {
            throw "$($item.Current.Name) uses a text glyph instead of cursor geometry"
        }
    }
    $sample = FindId TerminalPreviewSample $settings
    $selected = [SelectionItemPattern]::Pattern
    if (!$options[1].GetCurrentPattern($selected).Current.IsSelected -or $sample.Current.HelpText -cne 'Bar cursor') { throw 'Lost the pre-connect Bar cursor' }
    $toggle = FindId CursorBlinkSwitch $settings
    $blink = $toggle.GetCurrentPattern([TogglePattern]::Pattern)
    if ($toggle.Current.Name -cne 'Cursor blink' -or $blink.Current.ToggleState -ne 'Off') { throw 'Lost the pre-connect blink preference' }
    CheckLiveCursor t75 Steady Bar
    CursorProbe t75 "`e[4 q`e]4;1;rgb:12/34/56`a" '' 'to override the configured Bar with a steady underscore and custom red'
    # Home, then park the program's parser inside CUP. Wait for credit, not a sleep or the pipe write.
    CursorProbe t75 "`e[H`e[4;" '' 'to consume the unfinished cursor-position command'
    $blink.Toggle()
    [void](WaitFor 'blinking Bar without changing shape' { $sample.Current.HelpText -ceq 'Blinking Bar cursor' })
    CursorProbe t75 "3H`e[6n" "`e[4;3R" 'to finish the split CUP at row 4, column 3'
    CheckLiveCursor t75 Blinking Underscore # Blink alone must preserve the program's shape and colors.
    CheckProgramColor t75
    # REP uses the last printed graphic. A complete CSI inserted after '@' would clear that register.
    CursorProbe t75 "`e[4;3H@" '' 'to print a repeatable graphic'
    $blink.Toggle()
    [void](WaitFor 'steady Bar requested after printable text' { $sample.Current.HelpText -ceq 'Bar cursor' })
    CursorProbe t75 "`e[3b`e[6n" "`e[4;7R" 'to repeat all three graphics before the deferred blink change'
    CheckLiveCursor t75 Steady Underscore
    $blink.Toggle()
    [void](WaitFor 'blinking Bar restored' { $sample.Current.HelpText -ceq 'Blinking Bar cursor' })
    # The older user Off must not land after a newer DECSET, even if the command spans DATA frames.
    CursorProbe t75 'repeatable!' '' 'to retain a repeatable graphic'
    $blink.Toggle()
    [void](WaitFor 'Off requested at a printable prompt' { $sample.Current.HelpText -ceq 'Bar cursor' })
    CursorProbe t75 "`e[?12" '' 'to consume the prefix of DECSET 12'
    CursorProbe t75 'h' '' 'to complete the newer program blink request'
    CheckLiveCursor t75 Blinking Underscore
    $blink.Toggle()
    [void](WaitFor 'blinking choice restored' { $sample.Current.HelpText -ceq 'Blinking Bar cursor' })
    foreach ($item in $options[0,2,3,4]) {
        $item.GetCurrentPattern($selected).Select()
        [void](WaitFor "preview $($item.Current.Name) cursor" {
            $item.GetCurrentPattern($selected).Current.IsSelected -and $sample.Current.HelpText -ceq "Blinking $($item.Current.Name) cursor"
        })
    }
    $blink.Toggle()
    [void](WaitFor 'steady EmptyBox without changing shape' { $sample.Current.HelpText -ceq 'EmptyBox cursor' })
    $options[2].GetCurrentPattern($selected).Select()
    [void](WaitFor 'steady Underscore cursor' { $sample.Current.HelpText -ceq 'Underscore cursor' })
    CheckLiveCursor t75 Steady Underscore
    CloseSettings $settings

    # A program can override its cursor, but its choice must not carry over to another pane.
    CheckLiveCursor t75 Blinking Underscore -programBlinks
    SelectSpace core-local Unassigned $unassigned t77
    CheckLiveCursor t77 Steady Underscore
}
