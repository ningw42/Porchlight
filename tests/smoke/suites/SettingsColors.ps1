using namespace System.Windows.Automation

. "$PSScriptRoot/../fixture/SettingsWindow.ps1"
. "$PSScriptRoot/../fixture/TerminalProbes.ps1"

function CheckAppearance($settings, $mode, $tint) {
    [void](WaitFor "$mode color mode and tint $tint on Appearance" {
        $picker = FindId ColorModePicker $settings
        if (!$picker) { return }
        $choices = @(SegmentedItems $picker)
        $selected = $picker.GetCurrentPattern([SelectionPattern]::Pattern).Current.GetSelection()
        $toggle = FindId TintAppSwitch $settings
        ($choices.Current.Name -join ',') -ceq 'System,Light,Dark' -and $selected.Count -eq 1 -and $selected[0].Current.Name -ceq $mode -and
            $toggle -and $toggle.GetCurrentPattern([TogglePattern]::Pattern).Current.ToggleState -eq $tint
    })
}
function CheckMacchiatoResets($address) {
    foreach ($case in @(
        @('4;1', '104;1', '#ED8796'), @('4;1', '104', '#ED8796'), @('10', '110', '#CAD3F5'),
        @('11', '111', '#24273A'), @('12', '112', '#F4DBD6'), @('17', '117', '#5B6078')
    )) {
        $slot, $reset, $color = $case
        CheckColor $address $slot '#123456' "to override $slot" "`e]$slot;rgb:12/34/56`a"
        CheckColor $address $slot $color "to restore Macchiato's $slot via OSC $reset" "`e]$reset`a"
    }
}

$systemTheme = ExpectedSystemTheme

Invoke-SmokeFixture -BeforeConnect {
    $settings = OpenSettings # The fake peer has not even read the gateway hello.
    CheckAppearance $settings System Off
    WaitForAppTheme $settings $systemTheme 'startup System mode'
    ChooseScheme $settings Light 'Catppuccin Latte' 'Catppuccin Latte' 'Catppuccin Latte'
    ChooseScheme $settings Dark $darkSchemes 'Catppuccin Mocha' 'Catppuccin Frappe'
    $modes = @(SegmentedItems (FindId ColorModePicker $settings))
    $modes[2].GetCurrentPattern([SelectionItemPattern]::Pattern).Select() # Dark in the verified order.
    WaitForAppTheme $settings Dark 'live switch to Dark before connect'
    (FindId TintAppSwitch $settings).GetCurrentPattern([TogglePattern]::Pattern).Toggle()
    SelectSettingsPage $settings Terminal
    [void](WaitForTerminalText TerminalPreviewSample $settings $previewLines)
    # An active scheme change should reapply the chosen cursor, but an inactive edit must not.
    SetSteadyCursor $settings Bar
    SelectSettingsPage $settings Appearance
    CheckAppearance $settings Dark On
    CloseSettings $settings
} -Test {
    SelectSpace core-local Personal $personal t75
    $live = WaitForTerminalText PaneHost $root 'Fixture t75'
    $originalPane = $live.DocumentRange.GetEnclosingElement()
    CheckLiveCursor t75 Steady Bar # Edited before any connection existed.
    WaitForMainWindowTheme Dark 'connected MainWindow retaining Dark'
    $settings = OpenSettings
    CheckAppearance $settings Dark On
    WaitForAppTheme $settings Dark 'reopened SettingsWindow in Dark'
    CheckColor t75 '4;1' '#E78284' 'to start with Frappe red'
    $modes = @(SegmentedItems (FindId ColorModePicker $settings))
    CursorProbe t75 "`e[3 q" '' 'to choose a blinking underline independent of the configured cursor'
    CheckLiveCursor t75 Blinking Underscore
    CursorProbe t75 "`e[2;" '' 'to leave a cursor-position command unfinished during the switch'
    $modes[1].GetCurrentPattern([SelectionItemPattern]::Pattern).Select()
    CursorProbe t75 "3H`e[6n" "`e[2;3R" 'to finish the split CUP despite the pending local blink request'
    CheckLiveCursor t75 Steady Bar
    CheckColor t75 '4;1' '#D20F39' 'to change to Latte red in place'
    WaitForAppTheme $settings Light 'live switch to Light'
    CloseSettings $settings
    $settings = OpenSettings
    CheckAppearance $settings Light On
    WaitForAppTheme $settings Light 'reopened SettingsWindow in Light'
    $modes = @(SegmentedItems (FindId ColorModePicker $settings))
    CursorProbe t75 "`e[3 q`e]4;1;rgb:12/34/56`a" '' 'to override the active cursor and red again'
    ChooseScheme $settings Dark $darkSchemes 'Catppuccin Frappe' 'Catppuccin Macchiato'
    CheckProgramColor t75 # An inactive picker must not reload the pane.
    CheckLiveCursor t75 Blinking Underscore
    WaitForAppTheme $settings Light 'inactive Dark scheme edit preserves Light UI'
    $modes[2].GetCurrentPattern([SelectionItemPattern]::Pattern).Select()
    CheckColor t75 '4;1' '#ED8796' 'to switch to the chosen Macchiato palette'
    CheckLiveCursor t75 Steady Bar
    WaitForAppTheme $settings Dark 'live switch back to Dark'
    # Returning to System from both forced modes must read Windows' live default app mode (never stale ActualTheme).
    $expectedSystemRed = if ($systemTheme -ceq 'Light') { '#D20F39' } else { '#ED8796' }
    $modes[0].GetCurrentPattern([SelectionItemPattern]::Pattern).Select()
    CheckColor t75 '4;1' $expectedSystemRed 'to restore the System terminal palette after Dark'
    WaitForAppTheme $settings $systemTheme 'return from Dark to System'
    $modes[1].GetCurrentPattern([SelectionItemPattern]::Pattern).Select()
    CheckColor t75 '4;1' '#D20F39' 'to force Light before returning to System'
    WaitForAppTheme $settings Light 'forced Light before returning to System'
    $modes[0].GetCurrentPattern([SelectionItemPattern]::Pattern).Select()
    CheckColor t75 '4;1' $expectedSystemRed 'to restore the System terminal palette after Light'
    WaitForAppTheme $settings $systemTheme 'return from Light to System'
    $modes[2].GetCurrentPattern([SelectionItemPattern]::Pattern).Select()
    CheckColor t75 '4;1' '#ED8796' 'to restore Macchiato before reset checks'
    WaitForAppTheme $settings Dark 'restored Dark before reset checks'
    # Confirm runtime PreferredTheme changes did not disturb MainWindow's collapsed custom title bar.
    [void](WaitFor 'custom title bar height and caption hit-testing intact after theme switches' {
        $scale = [PorchlightChrome]::GetDpiForWindow($hwnd) / 96.0
        $row = (FindId AppTitleBar).Current.BoundingRectangle
        if (!$row -or $row.IsEmpty -or [Math]::Abs($row.Height / $scale - 40) -gt 1) { return $false }
        $roles = @{ Minimize=8; Maximize=9; Close=20 }
        foreach ($id in $roles.Keys) {
            $r = (FindId $id).Current.BoundingRectangle
            if (!$r -or $r.IsEmpty -or [PorchlightChrome]::Hit($hwnd, $r.Left + $r.Width / 2, $r.Bottom - 2 * $scale) -ne $roles[$id]) { return $false }
        }
        $true
    })
    CheckMacchiatoResets t75 # Verify the original pane's reset defaults, not just its current colors.
    SelectSettingsPage $settings Terminal
    WaitForSettingsWindowTheme $settings Dark 'Terminal settings page in Dark'
    $text = WaitForTerminalText TerminalPreviewSample $settings $previewLines
    [void](WaitFor 'Macchiato yellow in the native preview' {
        $git = $text.DocumentRange.FindText('git', $false, $false)
        $git -and $git.GetAttributeValue([TextPattern]::ForegroundColorAttribute) -eq 0x9FD4EE # COLORREF: #EED49F
    })
    CloseSettings $settings
    $mounted = WaitForTerminalText PaneHost $root 'Fixture t75'
    if (!$originalPane.Equals($mounted.DocumentRange.GetEnclosingElement())) { throw 'Changing schemes replaced the active terminal' }

    SelectSpace core-local Unassigned $unassigned t77
    CheckColor t77 '4;1' '#ED8796' 'to mount the retained Macchiato palette'
    CheckMacchiatoResets t77 # New panes must establish the same reset defaults.
}

# A launch import can share a built-in name but have different colors. Don't read the user's WT settings.
$wt = New-TemporaryFile
try {
    $custom = Get-Content -Raw "$PSScriptRoot/../../../src/Porchlight.Core/Configuration/Catppuccin/mocha.json" | ConvertFrom-Json
    $custom.red = '#123456'
    @{ profiles=@{defaults=@{font=@{}}}; schemes=@($custom) } | ConvertTo-Json -Depth 6 | Set-Content $wt
    Invoke-SmokeFixture -FontArguments @("--wt-font=$($wt.FullName)",'--wt-scheme=Catppuccin Mocha') -Test {
        SelectSpace core-local Personal $personal t75
        CheckColor t75 '4;1' '#123456' 'to start with the imported red in System mode'
        $settings = OpenSettings
        WaitForAppTheme $settings $systemTheme 'imported scheme starts UI in System mode'
        $imported = 'Catppuccin Mocha (imported)'
        ChooseScheme $settings Light @('Catppuccin Latte', $imported) $imported $imported
        $modes = @(SegmentedItems (FindId ColorModePicker $settings))
        $modes[1].GetCurrentPattern([SelectionItemPattern]::Pattern).Select()
        WaitForAppTheme $settings Light 'imported scheme switches UI to Light'
        CheckColor t75 '4;1' '#123456' 'to keep imported red in Light mode'
        $modes[2].GetCurrentPattern([SelectionItemPattern]::Pattern).Select()
        WaitForAppTheme $settings Dark 'imported scheme switches UI to Dark'
        CheckColor t75 '4;1' '#123456' 'to keep imported red in Dark mode'
        CursorProbe t75 "`e[?12l" '' 'to request a steady cursor without setting a blink preference'
        ChooseScheme $settings Dark ($darkSchemes + $imported) $imported 'Catppuccin Mocha'
        CursorProbe t75 "`e[?12`$p" "`e[?12;2`$y" 'to leave blink alone when no preference was chosen'
        if ($root.Current.Name -like '*Catppuccin*') { throw 'Window title still names a terminal scheme' }
        CheckColor t75 '4;1' '#F38BA8' 'to distinguish built-in Mocha from the launch import'
        ChooseScheme $settings Dark ($darkSchemes + $imported) 'Catppuccin Mocha' $imported
        CheckColor t75 '4;1' '#123456' 'to return to the imported red'
        CloseSettings $settings
    }
} finally { Remove-Item -LiteralPath $wt.FullName }
