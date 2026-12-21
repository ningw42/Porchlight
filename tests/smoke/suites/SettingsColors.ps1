using namespace System.Windows.Automation

. "$PSScriptRoot/../fixture/SettingsWindow.ps1"
. "$PSScriptRoot/../fixture/ThemePixels.ps1"
. "$PSScriptRoot/../fixture/TerminalProbes.ps1"

function CheckAppearance($settings, $mode, $backdrop, $tint) {
    [void](WaitFor "$mode color mode, $backdrop backdrop, and tint $tint on Appearance" {
        $picker = FindId ColorModePicker $settings
        $backdropPicker = FindId BackdropPicker $settings
        $lightPicker = FindId LightSchemePicker $settings
        if (!$picker -or !$backdropPicker -or !$lightPicker) { return }
        $choices = @(SegmentedItems $picker)
        $selected = $picker.GetCurrentPattern([SelectionPattern]::Pattern).Current.GetSelection()
        $backdropChoices = @(SegmentedItems $backdropPicker)
        $backdropSelected = $backdropPicker.GetCurrentPattern([SelectionPattern]::Pattern).Current.GetSelection()
        $toggle = FindId TintAppSwitch $settings
        $modeRect = $picker.Current.BoundingRectangle
        $backdropRect = $backdropPicker.Current.BoundingRectangle
        $lightRect = $lightPicker.Current.BoundingRectangle
        ($choices.Current.Name -join ',') -ceq 'System,Light,Dark' -and $selected.Count -eq 1 -and $selected[0].Current.Name -ceq $mode -and
            $backdropPicker.Current.Name -ceq 'Backdrop' -and
            ($backdropChoices.Current.Name -join ',') -ceq 'Mica,Mica Alt,Acrylic,None' -and
            $backdropSelected.Count -eq 1 -and $backdropSelected[0].Current.Name -ceq $backdrop -and
            !$modeRect.IsEmpty -and !$backdropRect.IsEmpty -and !$lightRect.IsEmpty -and
            $modeRect.Bottom -lt $backdropRect.Top -and $backdropRect.Bottom -lt $lightRect.Top -and
            $toggle -and $toggle.GetCurrentPattern([TogglePattern]::Pattern).Current.ToggleState -eq $tint
    })
}
function CheckReactivatedSettingsColors($settings) {
    $settingsHwnd = [IntPtr]$settings.Current.NativeWindowHandle
    foreach ($bd in 'Acrylic','Mica','Mica Alt','None') {
        SelectBackdrop $settings $bd
        # Start and end in System; visit each directed transition without changing Windows settings.
        foreach ($mode in 'Dark','Light','System','Light','Dark','System') {
            $option = SegmentedItems (FindId ColorModePicker $settings) | Where-Object { $_.Current.Name -ceq $mode }
            $selection = $option.GetCurrentPattern([SelectionItemPattern]::Pattern)
            [void][PorchlightChrome]::SetForegroundWindow($hwnd)
            [void](WaitFor 'Settings inactive behind its fixture MainWindow' { [PorchlightChrome]::GetForegroundWindow() -eq $hwnd })
            # Resolve UIA before activating: select immediately, not a polling interval later.
            if (![PorchlightChrome]::SetForegroundWindow($settingsHwnd)) { throw 'Could not reactivate fixture Settings' }
            $selection.Select()
            [void](WaitFor "reactivated Settings with $mode selected" {
                [PorchlightChrome]::GetForegroundWindow() -eq $settingsHwnd -and $selection.Current.IsSelected
            })
            $expected = if ($mode -eq 'System') { $systemTheme } else { $mode }
            WaitForSettingsWindowTheme $settings $expected "reactivated $bd → $mode"
        }
    }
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
    CheckAppearance $settings System 'Mica Alt' Off
    WaitForAppTheme $settings $systemTheme 'startup System mode'
    ChooseScheme $settings Light 'Catppuccin Latte' 'Catppuccin Latte' 'Catppuccin Latte'
    ChooseScheme $settings Dark $darkSchemes 'Catppuccin Mocha' 'Catppuccin Frappe'
    SelectColorMode $settings Dark
    WaitForAppTheme $settings Dark 'live switch to Dark before connect'
    SelectBackdrop $settings Mica
    WaitForAppTheme $settings Dark 'live switch to Mica backdrop before connect'
    (FindId TintAppSwitch $settings).GetCurrentPattern([TogglePattern]::Pattern).Toggle()
    SelectSettingsPage $settings Terminal
    [void](WaitForTerminalText TerminalPreviewSample $settings $previewLines)
    # An active scheme change should reapply the chosen cursor, but an inactive edit must not.
    SetSteadyCursor $settings Bar
    SelectSettingsPage $settings Appearance
    CheckAppearance $settings Dark Mica On
    CloseSettings $settings
} -Test {
    SelectSpace core-local Personal $personal t75
    $live = WaitForTerminalText PaneHost $root 'Fixture t75'
    $originalPane = $live.DocumentRange.GetEnclosingElement()
    $view = $state.roots.t75
    if ($view.colors -cne '#c6d0f5 #303446 #f2d5cf') { throw 'Missing Frappe colors on attach' }
    CheckLiveCursor t75 Steady Bar # Edited before any connection existed.
    WaitForMainWindowTheme Dark 'connected MainWindow retaining Dark'
    $settings = OpenSettings
    CheckAppearance $settings Dark Mica On
    WaitForAppTheme $settings Dark 'reopened SettingsWindow in Dark + Mica'
    CheckColor t75 '4;1' '#E78284' 'to start with Frappe red'
    CursorProbe t75 "`e[3 q" '' 'to choose a blinking underline independent of the configured cursor'
    CheckLiveCursor t75 Blinking Underscore
    CursorProbe t75 "`e[2;" '' 'to leave a cursor-position command unfinished during the switch'
    SelectColorMode $settings Light
    [void](WaitFor 'live Latte FACTS' { $view.colors -ceq '#4c4f69 #eff1f5 #dc8a78' })
    CursorProbe t75 "3H`e[6n" "`e[2;3R" 'to finish the split CUP despite the pending local blink request'
    CheckLiveCursor t75 Steady Bar
    CheckColor t75 '4;1' '#D20F39' 'to change to Latte red in place'
    WaitForAppTheme $settings Light 'live switch to Light'
    CloseSettings $settings
    $settings = OpenSettings
    CheckAppearance $settings Light Mica On
    WaitForAppTheme $settings Light 'reopened SettingsWindow in Light'
    CursorProbe t75 "`e[3 q`e]4;1;rgb:12/34/56`a" '' 'to override the active cursor and red again'
    ChooseScheme $settings Dark $darkSchemes 'Catppuccin Frappe' 'Catppuccin Macchiato'
    CheckProgramColor t75 # An inactive picker must not reload the pane.
    CheckLiveCursor t75 Blinking Underscore
    WaitForAppTheme $settings Light 'inactive Dark scheme edit preserves Light UI'

    # Cycling all four window backdrops must keep custom title-bar height, tab alignment, and
    # windowed/maximized hit testing intact while never detaching the live pane or disturbing
    # OSC 4/10/11/12/17 colors, cursor state, or font cell height.
    CursorProbe t75 "`e]10;rgb:ab/cd/ef`a`e]11;rgb:11/22/33`a`e]12;rgb:44/55/66`a`e]17;rgb:77/88/99`a" '' 'to override OSC 10/11/12/17 before cycling backdrops'
    $liveRowHeight = WaitFor 'live terminal row height before backdrop cycle' { TerminalRowHeight $live 'Fixture' }
    $mainWindow = $root.GetCurrentPattern([WindowPattern]::Pattern)
    foreach ($bd in 'Acrylic','None','Mica Alt','Mica') {
        SelectBackdrop $settings $bd
        CheckAppearance $settings Light $bd On
        [void](WaitFor "windowed custom title bar, tab alignment, and hit testing intact under $bd" {
            (CaptionFits 40) -and (TabsInCaption $personal.t75)
        })
        foreach ($visualState in 'Maximized','Normal') {
            (Pattern Maximize ([InvokePattern]::Pattern)).Invoke()
            $height = if ($visualState -eq 'Maximized') { 32 } else { 40 }
            $action = if ($visualState -eq 'Maximized') { 'Restore' } else { 'Maximize' }
            [void](WaitFor "$visualState title bar ($height DIP) and tab alignment under $bd" {
                $mainWindow.Current.WindowVisualState -eq $visualState -and (FindId Maximize).Current.Name -ceq $action -and
                (CaptionFits $height) -and (TabsInCaption $personal.t75)
            })
        }
        if ($toggle.Current.ToggleState -ne 'On') {
            $toggle.Toggle()
            [void](WaitFor "sidebar reopened after restore under $bd" { SettingsButton })
        }
        CheckProgramColors t75
        CheckLiveCursor t75 Blinking Underscore
        if ((TerminalRowHeight $live 'Fixture') -ne $liveRowHeight) { throw "Switching backdrop to $bd altered live terminal row height" }
    }

    # Backdrop = None must honor forced Light, forced Dark (including opposite-to-OS polarity),
    # and System mode across both MainWindow (drag area, sidebar, title-bar buttons) and SettingsWindow.
    SelectBackdrop $settings None
    $oppositeTheme = if ($systemTheme -ceq 'Light') { 'Dark' } else { 'Light' }
    SelectColorMode $settings $oppositeTheme
    CheckAppearance $settings $oppositeTheme None On
    WaitForAppTheme $settings $oppositeTheme "None backdrop with opposite-to-OS $oppositeTheme mode"
    CloseSettings $settings
    $settings = OpenSettings
    CheckAppearance $settings $oppositeTheme None On
    WaitForAppTheme $settings $oppositeTheme "reopened SettingsWindow in None + $oppositeTheme"
    SelectColorMode $settings $systemTheme
    CheckAppearance $settings $systemTheme None On
    WaitForAppTheme $settings $systemTheme "None backdrop switched in place to $systemTheme"
    SelectColorMode $settings System
    CheckAppearance $settings System None On
    WaitForAppTheme $settings $systemTheme 'None backdrop returned to System mode'
    CheckReactivatedSettingsColors $settings

    # Material behavior checks when Windows Transparency Effects are on and High Contrast is off:
    # Acrylic reflects contrasting backing surfaces while None stays opaque; Mica vs Mica Alt contrasts on Win11.
    SelectColorMode $settings Light
    WaitForAppTheme $settings Light 'Light mode before material checks'
    $settingsHwnd = [IntPtr]$settings.Current.NativeWindowHandle
    $mainDragRect = { param($s) MainWindowTitleBarDragRect $s }
    $settingsNavRect = { param($s) SettingsWindowNavPaneRect $settings $s }
    WaitForBackdropOpacity $settingsHwnd $settingsNavRect Opaque 'None SettingsWindow nav pane'
    WaitForBackdropOpacity $hwnd $mainDragRect Opaque 'None MainWindow title bar drag area'

    SelectBackdrop $settings Acrylic
    CheckAppearance $settings Light Acrylic On
    WaitForBackdropOpacity $settingsHwnd $settingsNavRect Translucent 'Acrylic SettingsWindow nav pane'
    WaitForBackdropOpacity $hwnd $mainDragRect Translucent 'Acrylic MainWindow title bar drag area'
    CloseSettings $settings
    $settings = OpenSettings
    CheckAppearance $settings Light Acrylic On
    $settingsHwnd = [IntPtr]$settings.Current.NativeWindowHandle
    $settingsNavRect = { param($s) SettingsWindowNavPaneRect $settings $s }
    WaitForBackdropOpacity $settingsHwnd $settingsNavRect Translucent 'reopened SettingsWindow retaining Acrylic'

    # Transition Mica Alt -> Mica -> Mica Alt ONCE globally; gate only pixel contrast probes so
    # eligible and skipped runs execute the same UI selections and leave Mica Alt selected.
    $canCheckMicaPixels = Test-BackdropPixelEligibility -RequireMica
    if (!$canCheckMicaPixels) {
        Write-Host 'Skipping Mica Alt vs Mica pixel contrast check: requires Windows 11 with Transparency Effects enabled and High Contrast off.'
    }
    SelectBackdrop $settings 'Mica Alt'
    CheckAppearance $settings Light 'Mica Alt' On
    if ($canCheckMicaPixels) {
        $settingsMicaAlt = SampleActiveBackdropLuma $settingsHwnd $settingsNavRect 'SettingsWindow nav pane Mica Alt'
        $mainMicaAlt = SampleActiveBackdropLuma $hwnd $mainDragRect 'MainWindow title bar drag area Mica Alt'
    }
    SelectBackdrop $settings Mica
    CheckAppearance $settings Light Mica On
    if ($canCheckMicaPixels) {
        $settingsMica = WaitForBackdropLumaContrast $settingsHwnd $settingsNavRect $settingsMicaAlt.Median Lighter 'SettingsWindow nav pane Mica'
        $mainMica = WaitForBackdropLumaContrast $hwnd $mainDragRect $mainMicaAlt.Median Lighter 'MainWindow title bar drag area Mica'
    }
    SelectBackdrop $settings 'Mica Alt'
    CheckAppearance $settings Light 'Mica Alt' On
    if ($canCheckMicaPixels) {
        [void](WaitForBackdropLumaContrast $settingsHwnd $settingsNavRect $settingsMica.Median Darker 'SettingsWindow nav pane restored Mica Alt')
        [void](WaitForBackdropLumaContrast $hwnd $mainDragRect $mainMica.Median Darker 'MainWindow title bar drag area restored Mica Alt')
    }

    SelectColorMode $settings Dark
    CheckColor t75 '4;1' '#ED8796' 'to switch to the chosen Macchiato palette'
    CheckLiveCursor t75 Steady Bar
    WaitForAppTheme $settings Dark 'live switch back to Dark'
    # Verify SidebarToggle remains legible in both unchecked and checked states after a runtime Light -> Dark switch.
    $toggle.Toggle()
    [void](WaitFor 'sidebar collapsed in Dark' { $toggle.Current.ToggleState -eq 'Off' })
    WaitForSidebarToggleTheme Dark 'unchecked SidebarToggle after runtime Light -> Dark'
    $toggle.Toggle()
    [void](WaitFor 'sidebar expanded in Dark' { $toggle.Current.ToggleState -eq 'On' })
    WaitForSidebarToggleTheme Dark 're-checked SidebarToggle after runtime Light -> Dark'
    # Returning to System from both forced modes must read Windows' live default app mode (never stale ActualTheme).
    $expectedSystemRed = if ($systemTheme -ceq 'Light') { '#D20F39' } else { '#ED8796' }
    SelectColorMode $settings System
    CheckColor t75 '4;1' $expectedSystemRed 'to restore the System terminal palette after Dark'
    WaitForAppTheme $settings $systemTheme 'return from Dark to System'
    SelectColorMode $settings Light
    CheckColor t75 '4;1' '#D20F39' 'to force Light before returning to System'
    WaitForAppTheme $settings Light 'forced Light before returning to System'
    SelectColorMode $settings System
    CheckColor t75 '4;1' $expectedSystemRed 'to restore the System terminal palette after Light'
    $systemColors = if ($systemTheme -ceq 'Light') { '#4c4f69 #eff1f5 #dc8a78' } else { '#cad3f5 #24273a #f4dbd6' }
    if ($view.colors -cne $systemColors) { throw 'FACTS did not follow the system theme' }
    WaitForAppTheme $settings $systemTheme 'return from Light to System'
    SelectColorMode $settings Dark
    CheckColor t75 '4;1' '#ED8796' 'to restore Macchiato before reset checks'
    WaitForAppTheme $settings Dark 'restored Dark before reset checks'
    # Confirm runtime PreferredTheme changes did not disturb MainWindow's collapsed custom title bar.
    [void](WaitFor 'custom title bar height and caption hit-testing intact after theme switches' { CaptionFits 40 })
    CheckMacchiatoResets t75 # Verify the original pane's reset defaults, not just its current colors.
    SelectSettingsPage $settings Terminal
    WaitForSettingsWindowTheme $settings Dark 'Terminal settings page in Dark'
    WaitForCursorVisualTheme $settings FilledBox Dark 'Dark mode cursor visual'
    $text = WaitForTerminalText TerminalPreviewSample $settings $previewLines
    [void](WaitFor 'Macchiato yellow on git and bright white on intense diff in the native preview' {
        (TextSpanColor $text 'git') -ceq '#EED49F' -and
            (TextSpanColor $text 'diff') -ceq '#B8C0E0'
    })
    CloseSettings $settings
    $mounted = WaitForTerminalText PaneHost $root 'Fixture t75'
    if (!$originalPane.Equals($mounted.DocumentRange.GetEnclosingElement())) { throw 'Changing schemes replaced the active terminal' }

    SelectSpace core-local Tools $tools t77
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
        SelectColorMode $settings Light
        WaitForAppTheme $settings Light 'imported scheme switches UI to Light'
        CheckColor t75 '4;1' '#123456' 'to keep imported red in Light mode'
        SelectColorMode $settings Dark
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
