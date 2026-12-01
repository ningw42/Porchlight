using namespace System.Windows.Automation

. "$PSScriptRoot/../fixture/SettingsWindow.ps1"
. "$PSScriptRoot/../fixture/TerminalProbes.ps1"

function NativeFace($text) {
    $text.DocumentRange.GetAttributeValue([TextPattern]::FontNameAttribute)
}
function TokensAre($picker, [string[]]$expected, [switch]$ordered) {
    if (!$picker -or $picker.GetCurrentPattern([ValuePattern]::Pattern).Current.Value) { return $false }
    $listItem = [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::ListItem)
    $names = foreach ($item in $picker.FindAll('Children', $listItem)) {
        if (FindId PART_RemoveButton $item) { $item.Current.Name }
    }
    if (!$ordered) { $names = $names | Sort-Object; $expected = $expected | Sort-Object }
    ($names -join ',') -ceq ($expected -join ',')
}
function RemoveChip($picker, $tag) {
    $listItem = [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::ListItem)
    $name = [PropertyCondition]::new([AutomationElement]::NameProperty, $tag)
    $chip = WaitFor "$tag chip" { $picker.FindFirst('Children', [AndCondition]::new($listItem, $name)) }
    (FindId PART_RemoveButton $chip).GetCurrentPattern([InvokePattern]::Pattern).Invoke()
}

$scratch = Join-Path ([IO.Path]::GetTempPath()) ('porchlight-smoke-settings-' + [guid]::NewGuid().ToString('N'))
try {
    # 1. Pre-connect Settings edits persist across immediate close and restart.
    $roundTripFile = Join-Path $scratch 'roundtrip\settings.toml'
    Invoke-SmokeFixture -SettingsPath $roundTripFile -BeforeConnect {
        $settings = OpenSettings
        ChooseScheme $settings Dark $darkSchemes 'Catppuccin Mocha' 'Catppuccin Macchiato'
        $modes = @(SegmentedItems (FindId ColorModePicker $settings))
        $modes[2].GetCurrentPattern([SelectionItemPattern]::Pattern).Select() # Dark
        (WaitFor 'tint switch' { FindId TintAppSwitch $settings }).GetCurrentPattern([TogglePattern]::Pattern).Toggle()

        SelectSettingsPage $settings Terminal
        [void](WaitForTerminalText TerminalPreviewSample $settings $previewLines)

        $fonts = WaitFor 'terminal font picker' {
            $p = FindId TerminalFontPicker $settings
            if ($p -and $p.Current.IsEnabled -and !$p.Current.IsOffscreen) { $p }
        }
        $fontValue = $fonts.GetCurrentPattern([ValuePattern]::Pattern)
        $fontValue.SetValue('Cascadia Code,')
        [void](WaitFor 'Cascadia Code token' { TokensAre $fonts 'Cascadia Code' -ordered })
        $fontValue.SetValue('Consolas,')
        [void](WaitFor 'ordered font families' { TokensAre $fonts 'Cascadia Code','Consolas' -ordered })

        $size = WaitFor 'font size editor' { FindId TerminalFontSize $settings }
        $edit = WaitFor 'font size input box' { FindId InputBox $size }
        $edit.SetFocus()
        $edit.GetCurrentPattern([ValuePattern]::Pattern).SetValue((12.3).ToString([cultureinfo]::CurrentCulture))
        (FindId TerminalCategory $settings).SetFocus()
        [void](WaitFor '12.3 pt font size committed' { $size.GetCurrentPattern([RangeValuePattern]::Pattern).Current.Value -eq 12.3 })

        $ligatures = (WaitFor 'ligatures switch' { FindId CodingLigaturesSwitch $settings }).GetCurrentPattern([TogglePattern]::Pattern)
        $ligatures.Toggle()
        [void](WaitFor 'ligatures Off' { $ligatures.Current.ToggleState -eq 'Off' })

        $features = WaitFor 'OpenType feature picker' {
            $p = FindId FeaturePicker $settings
            if ($p -and $p.Current.IsEnabled -and !$p.Current.IsOffscreen) { $p }
        }
        $featureValue = $features.GetCurrentPattern([ValuePattern]::Pattern)
        $featureEdit = WaitFor 'OpenType feature input' { FindId TextBox $features }
        $featureEdit.SetFocus()
        $featureEdit.GetCurrentPattern([ValuePattern]::Pattern).SetValue('ze')
        [void](WaitFor 'Cascadia Code feature candidates loaded' {
            $row = FindId 'FeatureSuggestion-zero' $settings
            $row -and !$row.Current.IsOffscreen
        })
        $featureValue.SetValue('zero,')
        [void](WaitFor 'zero chip added' { TokensAre $features zero })
        $featureValue.SetValue('ss01,')
        [void](WaitFor 'ss01 chip added' { TokensAre $features zero,ss01 })
        RemoveChip $features ss01
        [void](WaitFor 'ss01 chip explicitly disabled' { TokensAre $features zero })

        SetSteadyCursor $settings Underscore
        CloseSettings $settings
    } -Test { }

    if (!(Test-Path -LiteralPath $roundTripFile)) { throw 'Expected settings.toml to be written on close' }
    $saved = Get-Content -LiteralPath $roundTripFile -Raw
    foreach ($expected in @(
        'mode = "Dark"',
        'dark = "Catppuccin Macchiato"',
        'tint_app = true',
        'font_families = ["Cascadia Code", "Consolas"]',
        'font_size = 12.3',
        'cursor_shape = "Underscore"',
        'cursor_blink = false',
        'zero = 1',
        'ss01 = 0',
        'calt = 0',
        'liga = 0',
        'clig = 0',
        'dlig = 0',
        'hlig = 0'
    )) {
        if (!$saved.Contains($expected)) { throw "Missing '$expected' in persisted settings.toml:`n$saved" }
    }
    if ($saved.Contains('12.3000')) { throw "Unexpected floating-point drift in settings.toml:`n$saved" }

    Invoke-SmokeFixture -SettingsPath $roundTripFile -Test {
        SelectSpace core-local Personal $personal t75
        $live = WaitForTerminalText PaneHost $root 'Fixture t75'
        CheckColor t75 '4;1' '#ED8796' 'to launch with persisted Macchiato red'
        CheckLiveCursor t75 Steady Underscore
        [void](WaitFor 'persisted ordered font face on live pane' { (NativeFace $live) -ceq 'Cascadia Code, Consolas' })

        $settings = OpenSettings
        [void](WaitFor 'persisted Appearance controls' {
            $picker = FindId ColorModePicker $settings
            $tintControl = FindId TintAppSwitch $settings
            if (!$picker -or !$tintControl) { return }
            $modeSelected = $picker.GetCurrentPattern([SelectionPattern]::Pattern).Current.GetSelection()
            $tint = $tintControl.GetCurrentPattern([TogglePattern]::Pattern).Current.ToggleState
            $modeSelected.Count -eq 1 -and $modeSelected[0].Current.Name -ceq 'Dark' -and $tint -eq 'On'
        })
        ChooseScheme $settings Dark $darkSchemes 'Catppuccin Macchiato' 'Catppuccin Macchiato'

        SelectSettingsPage $settings Terminal
        [void](WaitForTerminalText TerminalPreviewSample $settings $previewLines)
        [void](WaitFor 'persisted Terminal controls' {
            $cursorPicker = FindId CursorShapePicker $settings
            $fontPicker = FindId TerminalFontPicker $settings
            $resetFonts = FindId ResetFontsButton $settings
            $sizeBox = FindId TerminalFontSize $settings
            $ligatureSwitch = FindId CodingLigaturesSwitch $settings
            $featurePicker = FindId FeaturePicker $settings
            $resetFeatures = FindId ResetFeaturesButton $settings
            $blinkSwitch = FindId CursorBlinkSwitch $settings
            $sample = FindId TerminalPreviewSample $settings
            if (!$cursorPicker -or !$fontPicker -or !$resetFonts -or !$sizeBox -or !$ligatureSwitch -or !$featurePicker -or !$resetFeatures -or !$blinkSwitch -or !$sample) { return }
            $options = @(SegmentedItems $cursorPicker)
            $options.Count -eq 5 -and
                (TokensAre $fontPicker 'Cascadia Code','Consolas' -ordered) -and
                $resetFonts.Current.IsEnabled -and
                $sizeBox.GetCurrentPattern([RangeValuePattern]::Pattern).Current.Value -eq 12.3 -and
                $ligatureSwitch.GetCurrentPattern([TogglePattern]::Pattern).Current.ToggleState -eq 'Off' -and
                (TokensAre $featurePicker zero) -and
                $resetFeatures.Current.IsEnabled -and
                $options[2].GetCurrentPattern([SelectionItemPattern]::Pattern).Current.IsSelected -and
                $blinkSwitch.GetCurrentPattern([TogglePattern]::Pattern).Current.ToggleState -eq 'Off' -and
                $sample.Current.HelpText -ceq 'Underscore cursor'
        })
        CloseSettings $settings
    }

    # 2. Ephemeral CLI overrides never leak into settings.toml when editing an unrelated setting.
    $cliFile = Join-Path $scratch 'cli-isolation\settings.toml'
    $wt = Join-Path $scratch 'wt.json'
    New-Item -ItemType Directory -Path $scratch -Force | Out-Null
    $custom = Get-Content -Raw "$PSScriptRoot/../../../src/Porchlight.Core/Configuration/Catppuccin/mocha.json" | ConvertFrom-Json
    $custom.red = '#123456'
    @{ profiles=@{defaults=@{font=@{}}}; schemes=@($custom) } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $wt

    Invoke-SmokeFixture -SettingsPath $cliFile -FontArguments @("--wt-font=$wt", '--wt-scheme=Catppuccin Mocha', '--face=Consolas, Cascadia Code', '--ss01=1') -BeforeConnect {
        $settings = OpenSettings
        $tint = WaitFor 'tint switch on Appearance page' { FindId TintAppSwitch $settings }
        $tint.GetCurrentPattern([TogglePattern]::Pattern).Toggle()
        [void](WaitFor 'tint enabled' { $tint.GetCurrentPattern([TogglePattern]::Pattern).Current.ToggleState -eq 'On' })
        CloseSettings $settings
    } -Test {
        SelectSpace core-local Personal $personal t75
        $live = WaitForTerminalText PaneHost $root 'Fixture t75'
        CheckColor t75 '4;1' '#123456' 'to keep imported scheme active during this run'
        [void](WaitFor 'CLI --face active during this run' { (NativeFace $live) -ceq 'Consolas, Cascadia Code' })
    }

    $cliSaved = Get-Content -LiteralPath $cliFile -Raw
    if (!$cliSaved.Contains('tint_app = true')) { throw "Expected tint_app = true in settings.toml:`n$cliSaved" }
    foreach ($leaked in 'Consolas','ss01','font_families','font_size','font_features','imported') {
        if ($cliSaved.Contains($leaked, [StringComparison]::OrdinalIgnoreCase)) {
            throw "CLI override '$leaked' leaked into settings.toml:`n$cliSaved"
        }
    }

    Invoke-SmokeFixture -SettingsPath $cliFile -Test {
        SelectSpace core-local Personal $personal t75
        $live = WaitForTerminalText PaneHost $root 'Fixture t75'
        [void](WaitFor 'default font restored without --face' { (NativeFace $live) -cne 'Consolas, Cascadia Code' })
        $settings = OpenSettings
        [void](WaitFor 'only tint_app persisted on relaunch' {
            $picker = FindId ColorModePicker $settings
            $tintControl = FindId TintAppSwitch $settings
            if (!$picker -or !$tintControl) { return }
            $modeSelected = $picker.GetCurrentPattern([SelectionPattern]::Pattern).Current.GetSelection()
            $tint = $tintControl.GetCurrentPattern([TogglePattern]::Pattern).Current.ToggleState
            $modeSelected.Count -eq 1 -and $modeSelected[0].Current.Name -ceq 'System' -and $tint -eq 'On'
        })
        ChooseScheme $settings Dark $darkSchemes 'Catppuccin Mocha' 'Catppuccin Mocha'
        SelectSettingsPage $settings Terminal
        [void](WaitForTerminalText TerminalPreviewSample $settings $previewLines)
        [void](WaitFor 'default Terminal settings without leaked CLI overrides' {
            $fontPicker = FindId TerminalFontPicker $settings
            $resetFonts = FindId ResetFontsButton $settings
            $sizeBox = FindId TerminalFontSize $settings
            $ligatureSwitch = FindId CodingLigaturesSwitch $settings
            $featurePicker = FindId FeaturePicker $settings
            $resetFeatures = FindId ResetFeaturesButton $settings
            $sample = FindId TerminalPreviewSample $settings
            if (!$fontPicker -or !$resetFonts -or !$sizeBox -or !$ligatureSwitch -or !$featurePicker -or !$resetFeatures -or !$sample) { return }
            (TokensAre $fontPicker @()) -and
                !$resetFonts.Current.IsEnabled -and
                $sizeBox.GetCurrentPattern([RangeValuePattern]::Pattern).Current.Value -eq 14 -and
                $ligatureSwitch.GetCurrentPattern([TogglePattern]::Pattern).Current.ToggleState -eq 'On' -and
                (TokensAre $featurePicker @()) -and
                !$resetFeatures.Current.IsEnabled -and
                $sample.Current.HelpText -ceq 'Blinking Vintage cursor'
        })
        CloseSettings $settings
    }

    # 3. Malformed settings.toml surfaces a dedicated warning and preserves exact file bytes on close.
    $badDir = Join-Path $scratch 'malformed'
    New-Item -ItemType Directory -Path $badDir -Force | Out-Null
    $badFile = Join-Path $badDir 'settings.toml'
    $badBytes = [Text.UTF8Encoding]::new($false).GetBytes("[appearance`nmode = `"Dark`"`n# keep untouched`n")
    [IO.File]::WriteAllBytes($badFile, $badBytes)

    Invoke-SmokeFixture -SettingsPath $badFile -BeforeConnect {
        [void](WaitFor 'dedicated SettingsStatus warning for malformed settings.toml' {
            $notice = FindId SettingsStatus
            $notice -and !$notice.Current.IsOffscreen -and $notice.Current.Name.Contains('settings.toml')
        })
    } -Test {
        [void](WaitFor 'SettingsStatus remains visible alongside clean gateway Status' {
            $notice = FindId SettingsStatus
            $notice -and !$notice.Current.IsOffscreen -and (StatusHidden)
        })
        $settings = OpenSettings
        [void](WaitFor 'defaults active after malformed file warning' {
            $picker = FindId ColorModePicker $settings
            if (!$picker) { return }
            $modeSelected = $picker.GetCurrentPattern([SelectionPattern]::Pattern).Current.GetSelection()
            $modeSelected.Count -eq 1 -and $modeSelected[0].Current.Name -ceq 'System'
        })
        CloseSettings $settings
    }

    $afterBadBytes = [IO.File]::ReadAllBytes($badFile)
    if ($afterBadBytes.Length -ne $badBytes.Length -or [Linq.Enumerable]::SequenceEqual($badBytes, $afterBadBytes) -ne $true) {
        throw 'Malformed settings.toml bytes were altered on close'
    }
} finally {
    if (Test-Path -LiteralPath $scratch) { Remove-Item -LiteralPath $scratch -Recurse -Force }
}
