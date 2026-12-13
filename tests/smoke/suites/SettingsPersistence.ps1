using namespace System.Windows.Automation

. "$PSScriptRoot/../fixture/SettingsWindow.ps1"
. "$PSScriptRoot/../fixture/ThemePixels.ps1"
. "$PSScriptRoot/../fixture/TerminalProbes.ps1"

# Launch Porchlight without any gateway listener so we can edit Settings and immediately
# request MainWindow close without waiting for a gateway handshake or the debounce timer.
function Invoke-OfflineSettingsSession(
    [Parameter(Mandatory)][string]$SettingsPath,
    [Parameter(Mandatory)][scriptblock]$EditAndClose,
    [hashtable]$ChildEnvironment = @{}) {
    $name = 'porchlight-smoke-offline-' + [guid]::NewGuid().ToString('N')
    $peer = [pscustomobject]@{ State = 'Running' }
    $viewer = $root = $null
    try {
        $start = [Diagnostics.ProcessStartInfo]::new($exePath); $start.UseShellExecute = $false
        $start.Environment['HERDR_APP_HOME'] = Join-Path ([IO.Path]::GetTempPath()) $name
        foreach ($key in $ChildEnvironment.Keys) {
            if ($null -eq $ChildEnvironment[$key]) { [void]$start.Environment.Remove($key) }
            else { $start.Environment[$key] = $ChildEnvironment[$key] }
        }
        $start.ArgumentList.Add("--pipe=\\.\pipe\$name")
        $start.ArgumentList.Add("--settings=$SettingsPath")
        $viewer = [Diagnostics.Process]::Start($start)
        $hwnd = WaitFor 'offline viewer HWND' { $viewer.Refresh(); if ($viewer.MainWindowHandle -ne [IntPtr]::Zero) { $viewer.MainWindowHandle } }
        $root = [AutomationElement]::FromHandle($hwnd)
        if ($root.Current.ProcessId -ne $viewer.Id) { throw 'Wrong HWND owner' }
        $toggle = Pattern SidebarToggle ([TogglePattern]::Pattern)
        if ($toggle.Current.ToggleState -ne 'On') { $toggle.Toggle() }

        & $EditAndClose

        if (!$viewer.WaitForExit(5000)) { throw 'Offline viewer did not close normally' }
        if ($viewer.ExitCode -ne 0) { throw "Offline viewer exit code $($viewer.ExitCode)" }
    } finally {
        try {
            if ($viewer -and !$viewer.HasExited) { $viewer.Kill(); $viewer.WaitForExit() }
        } finally {
            if ($viewer) { $viewer.Dispose() }
        }
    }
}

function CheckFlatClipboardPermission($toml, $value) {
    $terminal = $toml -csplit '(?m)(?=^\[)' | Where-Object { $_.StartsWith('[terminal]') }
    if ($toml.Contains('[terminal.clipboard]') -or ($terminal -split '\r?\n') -cnotcontains "allow_osc52_clipboard_write = $value") {
        throw "Expected flat [terminal] allow_osc52_clipboard_write = $value"
    }
}

$scratch = Join-Path ([IO.Path]::GetTempPath()) ('porchlight-smoke-settings-' + [guid]::NewGuid().ToString('N'))
try {
    # 0. Absent explicit --pipe shows a visible, non-empty gateway Status without ever invoking
    # herdr-core/hc (not even --version), while Settings stays independently usable and unchanged clicks never write settings.toml.
    $noopFile = Join-Path $scratch 'noop\settings.toml'
    $isolatedState = Join-Path $scratch 'isolated-herdr-state'
    $isolatedConfig = Join-Path $scratch 'isolated-herdr-config'
    $isolatedSession = 'pl-offline-' + [guid]::NewGuid().ToString('N').Substring(0, 12)
    $sentinelBin = Join-Path $scratch 'sentinel-bin'
    $fakeHcProj = (Resolve-Path "$PSScriptRoot/../../Porchlight.FakeHc/Porchlight.FakeHc.csproj").Path
    & dotnet build $fakeHcProj -c Debug -o $sentinelBin --nologo -v quiet | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Failed to build Porchlight.FakeHc sentinel for offline --pipe smoke check.' }
    $sentinelExe = Join-Path $sentinelBin 'Porchlight.FakeHc.exe'
    Copy-Item -LiteralPath $sentinelExe -Destination (Join-Path $sentinelBin 'herdr-core.exe') -Force
    Copy-Item -LiteralPath $sentinelExe -Destination (Join-Path $sentinelBin 'hc.exe') -Force
    Set-Content -LiteralPath (Join-Path $sentinelBin 'mode.txt') -Value 'sentinel' -NoNewline

    # Self-test the sentinel so a silent wiring bug can never mask a probe invocation.
    $sentinelMarker = Join-Path $sentinelBin 'invoked.txt'
    & (Join-Path $sentinelBin 'herdr-core.exe') --version | Out-Null
    if (!(Test-Path -LiteralPath $sentinelMarker)) { throw 'Sentinel self-test failed to write invoked.txt.' }
    Remove-Item -LiteralPath $sentinelMarker -Force

    Invoke-OfflineSettingsSession -SettingsPath $noopFile -ChildEnvironment @{
        PATH = "$sentinelBin;$env:PATH"
        HC_SOCKET = $null
        HC_TERMINAL_SOCKET = $null
        HC_TERMINAL_ID = $null
        HC_SCOPE = $null
        HC_SESSION = $isolatedSession
        XDG_STATE_HOME = $isolatedState
        XDG_CONFIG_HOME = $isolatedConfig
    } -EditAndClose {
        $settings = OpenSettings
        [void](WaitFor 'initial Mica Alt backdrop on Appearance' { (SelectedBackdrop $settings) -ceq 'Mica Alt' })
        SelectBackdrop $settings 'Mica Alt'
        SelectSettingsPage $settings Terminal
        [void](WaitForTerminalText TerminalPreviewSample $settings $previewLines)
        if ((SettingsToggle $settings CopyOnSelectionSwitch).Current.ToggleState -ne 'Off' -or (SettingsToggle $settings AllowOsc52ClipboardWriteSwitch).Current.ToggleState -ne 'Off') {
            throw 'Expected both omitted clipboard switches to display Off'
        }
        [void](WaitFor 'initial Bright intense text style on Terminal' { (SelectedIntenseTextStyle $settings) -ceq 'Bright' })
        SelectIntenseTextStyle $settings Bright
        SelectScrollbarVisibility $settings Visible
        SelectSettingsPage $settings Appearance
        SelectBackdrop $settings 'Mica Alt'
        SelectSettingsPage $settings Terminal
        [void](WaitForTerminalText TerminalPreviewSample $settings $previewLines)
        SelectIntenseTextStyle $settings Bright
        SelectScrollbarVisibility $settings Visible
        CloseSettings $settings
        $gatewayStatus = WaitFor 'visible gateway Status for absent explicit --pipe' {
            $status = FindId Status
            if ($status -and !$status.Current.IsOffscreen -and ![string]::IsNullOrWhiteSpace($status.Current.Name)) {
                $status.Current.Name
            }
        }
        if ($gatewayStatus.Contains('Starting HerdR')) {
            throw "Explicit --pipe must never auto-start HerdR, but Status showed: $gatewayStatus"
        }
        if (!$gatewayStatus.Contains('selected pipe')) {
            throw "Expected explicit --pipe Status mentioning selected pipe, got: $gatewayStatus"
        }
        (Pattern Close ([InvokePattern]::Pattern)).Invoke()
    }
    if (Test-Path -LiteralPath (Split-Path $noopFile)) {
        throw "Browsing Settings and clicking unchanged backdrop/intense/scrollbar choices must not create $(Split-Path $noopFile)"
    }
    if (Test-Path -LiteralPath $sentinelMarker) {
        $observed = Get-Content -LiteralPath $sentinelMarker -Raw
        throw "Explicit --pipe must never invoke herdr-core/hc (not even --version), but sentinel recorded: $observed"
    }
    if (Test-Path -LiteralPath $isolatedState) {
        throw "Explicit --pipe must never spawn herdr-core, but $isolatedState was created"
    }

    # 1. Pre-connect Settings edits persist across immediate MainWindow close (no gateway, no debounce wait) and restart.
    $roundTripFile = Join-Path $scratch 'roundtrip\settings.toml'
    Invoke-OfflineSettingsSession -SettingsPath $roundTripFile -EditAndClose {
        $settings = OpenSettings
        ChooseScheme $settings Dark $darkSchemes 'Catppuccin Mocha' 'Catppuccin Macchiato'
        SelectColorMode $settings Dark
        SelectBackdrop $settings None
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

        # Make the final deliberate edit and immediately request MainWindow closure
        # without closing Settings first, connecting to a gateway, or waiting for debounce.
        $closeButton = Pattern Close ([InvokePattern]::Pattern)
        SelectIntenseTextStyle $settings Bold
        $underscore = WaitFor 'Underscore cursor option' {
            SegmentedItems (FindId CursorShapePicker $settings) | Where-Object { $_.Current.Name -ceq 'Underscore' }
        }
        $underscore.GetCurrentPattern([SelectionItemPattern]::Pattern).Select()
        $blink = (FindId CursorBlinkSwitch $settings).GetCurrentPattern([TogglePattern]::Pattern)
        if ($blink.Current.ToggleState -eq 'On') { $blink.Toggle() }
        SelectScrollbarVisibility $settings Hidden
        (SettingsToggle $settings CopyOnSelectionSwitch).Toggle()
        (SettingsToggle $settings AllowOsc52ClipboardWriteSwitch).Toggle()
        $closeButton.Invoke()
    }

    if (!(Test-Path -LiteralPath $roundTripFile)) { throw 'Expected settings.toml to be written on immediate close' }
    $saved = Get-Content -LiteralPath $roundTripFile -Raw
    foreach ($expected in @(
        'mode = "Dark"',
        'backdrop = "None"',
        'dark = "Catppuccin Macchiato"',
        'tint_app = true',
        'font_families = ["Cascadia Code", "Consolas"]',
        'font_size = 12.3',
        'cursor_shape = "Underscore"',
        'cursor_blink = false',
        'scrollbar_visibility = "Hidden"',
        'intense_text_style = "bold"',
        'copy_on_selection = true',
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
    CheckFlatClipboardPermission $saved true
    if ($saved.Contains('[terminal.scrolling]')) { throw "Unexpected nested [terminal.scrolling] table in settings.toml:`n$saved" }
    if ($saved.Contains('12.3000')) { throw "Unexpected floating-point drift in settings.toml:`n$saved" }

    Invoke-SmokeFixture -SettingsPath $roundTripFile -Test {
        SelectSpace core-local Personal $personal t75
        $live = WaitForTerminalText PaneHost $root 'Fixture t75'
        CheckColor t75 '4;1' '#ED8796' 'to launch with persisted Macchiato red'
        CheckLiveCursor t75 Steady Underscore
        [void](WaitFor 'persisted ordered font face on live pane' { (NativeFace $live) -ceq 'Cascadia Code, Consolas' })
        [void](WaitForScrollbarGutter ($live.DocumentRange.GetEnclosingElement()) $false 'relaunched live pane (persisted Hidden)')
        CursorProbe t75 "`e[1;37mPERSIST_BOLD`e[m`r`n" '' 'to verify persisted Bold intense text style on live pane'
        [void](WaitFor 'persisted Bold (non-bright) Macchiato white on live pane' { (TextSpanColor $live 'PERSIST_BOLD') -ceq '#A5ADCB' })
        WaitForMainWindowTheme Dark 'persisted Dark + None startup'
        WaitForBackdropOpacity $hwnd { param($s) MainWindowTitleBarDragRect $s } Opaque 'persisted None startup MainWindow'

        $settings = OpenSettings
        [void](WaitFor 'persisted Appearance controls' {
            $picker = FindId ColorModePicker $settings
            $tintControl = FindId TintAppSwitch $settings
            if (!$picker -or !$tintControl) { return }
            $modeSelected = $picker.GetCurrentPattern([SelectionPattern]::Pattern).Current.GetSelection()
            $tint = $tintControl.GetCurrentPattern([TogglePattern]::Pattern).Current.ToggleState
            $modeSelected.Count -eq 1 -and $modeSelected[0].Current.Name -ceq 'Dark' -and
                (SelectedBackdrop $settings) -ceq 'None' -and
                $tint -eq 'On'
        })
        WaitForSettingsWindowTheme $settings Dark 'persisted Dark + None startup'
        WaitForBackdropOpacity ([IntPtr]$settings.Current.NativeWindowHandle) { param($s) SettingsWindowNavPaneRect $settings $s } Opaque 'persisted None startup SettingsWindow nav pane'
        WaitForBackdropOpacity ([IntPtr]$settings.Current.NativeWindowHandle) { (HitTestedSettingsTitleBar $settings).Drag } Opaque 'persisted None startup SettingsWindow title bar'
        ChooseScheme $settings Dark $darkSchemes 'Catppuccin Macchiato' 'Catppuccin Macchiato'

        SelectSettingsPage $settings Terminal
        $previewText = WaitForTerminalText TerminalPreviewSample $settings $previewLines
        [void](WaitForScrollbarGutter ($previewText.DocumentRange.GetEnclosingElement()) $false 'relaunched preview (persisted Hidden)')
        [void](WaitFor 'persisted Terminal controls' {
            $cursorPicker = FindId CursorShapePicker $settings
            $fontPicker = FindId TerminalFontPicker $settings
            $resetFonts = FindId ResetFontsButton $settings
            $sizeBox = FindId TerminalFontSize $settings
            $ligatureSwitch = FindId CodingLigaturesSwitch $settings
            $featurePicker = FindId FeaturePicker $settings
            $resetFeatures = FindId ResetFeaturesButton $settings
            $blinkSwitch = FindId CursorBlinkSwitch $settings
            $copy = SettingsToggle $settings CopyOnSelectionSwitch
            $sample = FindId TerminalPreviewSample $settings
            if (!$cursorPicker -or !$fontPicker -or !$resetFonts -or !$sizeBox -or !$ligatureSwitch -or !$featurePicker -or !$resetFeatures -or !$blinkSwitch -or !$copy -or !$sample) { return }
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
                $copy.Current.ToggleState -eq 'On' -and (SettingsToggle $settings AllowOsc52ClipboardWriteSwitch).Current.ToggleState -eq 'On' -and
                (SelectedIntenseTextStyle $settings) -ceq 'Bold' -and
                (TextSpanColor $previewText 'diff') -ceq '#A5ADCB' -and
                (SelectedScrollbarVisibility $settings) -ceq 'Hidden' -and
                $sample.Current.HelpText -ceq 'Underscore cursor'
        })
        (SettingsToggle $settings AllowOsc52ClipboardWriteSwitch).Toggle() # Fixture closes MainWindow next, with Settings still open.
    }
    $revoked = Get-Content -LiteralPath $roundTripFile -Raw
    CheckFlatClipboardPermission $revoked false
    # Restoring explicit false alongside Copy on selection On must not rewrite the file on navigation or close.
    [IO.File]::SetLastWriteTimeUtc($roundTripFile, [DateTime]::UnixEpoch)
    Invoke-OfflineSettingsSession -SettingsPath $roundTripFile -EditAndClose {
        $settings = OpenSettings
        SelectSettingsPage $settings Terminal
        if ((SettingsToggle $settings AllowOsc52ClipboardWriteSwitch).Current.ToggleState -ne 'Off' -or (SettingsToggle $settings CopyOnSelectionSwitch).Current.ToggleState -ne 'On') {
            throw 'Disabling clipboard permission did not persist independently of Copy on selection'
        }
        CloseSettings $settings
        (Pattern Close ([InvokePattern]::Pattern)).Invoke()
    }
    if ([IO.File]::GetLastWriteTimeUtc($roundTripFile) -ne [DateTime]::UnixEpoch) { throw 'Browsing changed the persisted clipboard settings' }

    # 1c. Final offline intense text style edit (Both -> "all") flushed by immediate MainWindow close restores Both in picker, preview, and first live pane.
    $intenseCloseFile = Join-Path $scratch 'intense-close\settings.toml'
    Invoke-OfflineSettingsSession -SettingsPath $intenseCloseFile -EditAndClose {
        $settings = OpenSettings
        SelectColorMode $settings Dark
        SelectSettingsPage $settings Terminal
        [void](WaitForTerminalText TerminalPreviewSample $settings $previewLines)
        $closeButton = Pattern Close ([InvokePattern]::Pattern)
        SelectIntenseTextStyle $settings Both
        $closeButton.Invoke()
    }
    if (!(Test-Path -LiteralPath $intenseCloseFile)) { throw 'Expected settings.toml to be written on immediate close after intense text style edit' }
    $intenseSaved = Get-Content -LiteralPath $intenseCloseFile -Raw
    $intenseLines = @($intenseSaved -split "\r?\n" | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    if (($intenseLines -join '|') -cne '[appearance]|mode = "Dark"|[terminal]|intense_text_style = "all"') {
        throw "Expected [appearance] mode = `"Dark`" and [terminal] intense_text_style = `"all`" in settings.toml, got:`n$intenseSaved"
    }

    Invoke-SmokeFixture -SettingsPath $intenseCloseFile -Test {
        # Observe the ACTUAL first live pane mounted at launch (t74 under Default, t76 under Select,
        # or the first committed tab t74 under Browse) before switching spaces.
        if (!$state.activeAddress) { CommitTerminal $localWork t74 }
        $firstAddress = $state.activeAddress
        $firstLive = WaitForTerminalText PaneHost $root "Fixture $firstAddress"
        $firstPane = $firstLive.DocumentRange.GetEnclosingElement()
        CursorProbe $firstAddress "`e[?25l`e[2J`e[H`e[1;37mPERSIST_ALL`e[m `e[1;36;48;2;0;0;0m0123456789WWW`e[m`r`n" '' 'to verify persisted Both intense text style on first live pane'
        $firstLive = WaitForTerminalText PaneHost $root 'PERSIST_ALL'
        [void](WaitFor 'persisted Both (bright) Mocha brightWhite on first live pane' { (TextSpanColor $firstLive 'PERSIST_ALL') -ceq '#BAC2DE' })
        $checkInk = !(WindowsHighContrastEnabled)
        if ($checkInk) {
            $restoredLiveInk = MeasureTextSpanInk $hwnd ($firstLive.DocumentRange.FindText('0123456789WWW', $false, $false)) 'restored first live pane (Both)' 'G' ''
        }

        $settings = OpenSettings
        $settingsHwnd = [IntPtr]$settings.Current.NativeWindowHandle
        SelectSettingsPage $settings Terminal
        $previewText = WaitForTerminalText TerminalPreviewSample $settings $previewLines
        [void](WaitFor 'persisted Both selected and Mocha brightWhite in preview' {
            (SelectedIntenseTextStyle $settings) -ceq 'Both' -and (TextSpanColor $previewText 'diff') -ceq '#BAC2DE'
        })
        if ($checkInk) {
            $restoredPreviewInk = MeasureTextSpanInk $settingsHwnd ($previewText.DocumentRange.FindText('0123456789', $false, $false)) 'restored preview (Both)' 'G' ''
            # Distinguish restored Both (IntenseIsBold=true) from default Bright (IntenseIsBold=false) on both preview and first live pane.
            SelectIntenseTextStyle $settings Bright
            $previewAfterBright = WaitForTerminalText TerminalPreviewSample $settings $previewLines
            [void](WaitFor 'preview diff stays Mocha brightWhite after switching Both -> Bright' { (TextSpanColor $previewAfterBright 'diff') -ceq '#BAC2DE' })
            $brightPreviewInk = MeasureTextSpanInk $settingsHwnd ($previewAfterBright.DocumentRange.FindText('0123456789', $false, $false)) 'preview switched to Bright' 'G' ''
            if ($restoredPreviewInk.ink -le 1.10 * $brightPreviewInk.ink) {
                throw "Restored Both preview ink ($($restoredPreviewInk.ink)) did not exceed Bright ($($brightPreviewInk.ink))"
            }
        }
        CloseSettings $settings

        if ($checkInk) {
            $liveAfterBright = WaitForTerminalText PaneHost $root 'PERSIST_ALL'
            if (!$firstPane.Equals($liveAfterBright.DocumentRange.GetEnclosingElement())) {
                throw 'Switching restored first live pane from Both to Bright replaced TermControl'
            }
            $brightLiveInk = MeasureTextSpanInk $hwnd ($liveAfterBright.DocumentRange.FindText('0123456789WWW', $false, $false)) 'first live pane switched to Bright' 'G' ''
            if ($restoredLiveInk.ink -le 1.10 * $brightLiveInk.ink) {
                throw "Restored Both first live pane ink ($($restoredLiveInk.ink)) did not exceed Bright ($($brightLiveInk.ink))"
            }
        }
    }

    # 1b. Final offline backdrop edit flushed by immediate MainWindow close restores Acrylic (distinct from default Mica Alt) on both windows.
    $backdropCloseFile = Join-Path $scratch 'backdrop-close\settings.toml'
    Invoke-OfflineSettingsSession -SettingsPath $backdropCloseFile -EditAndClose {
        $settings = OpenSettings
        SelectColorMode $settings Light
        $closeButton = Pattern Close ([InvokePattern]::Pattern)
        # Make backdrop the final edit immediately before MainWindow closure (no debounce wait, Settings still open).
        SelectBackdrop $settings Acrylic
        $closeButton.Invoke()
    }
    if (!(Test-Path -LiteralPath $backdropCloseFile)) { throw 'Expected settings.toml to be written on immediate close after backdrop edit' }
    $backdropSaved = Get-Content -LiteralPath $backdropCloseFile -Raw
    if (!$backdropSaved.Contains('backdrop = "Acrylic"')) { throw "Missing 'backdrop = `"Acrylic`"' in persisted settings.toml:`n$backdropSaved" }

    Invoke-SmokeFixture -SettingsPath $backdropCloseFile -Test {
        WaitForMainWindowTheme Light 'persisted Light + Acrylic startup'
        WaitForBackdropOpacity $hwnd { param($s) MainWindowTitleBarDragRect $s } Translucent 'persisted Acrylic startup MainWindow (distinct from Mica Alt)'
        $settings = OpenSettings
        [void](WaitFor 'persisted Acrylic selected on Appearance' { (SelectedBackdrop $settings) -ceq 'Acrylic' })
        WaitForSettingsWindowTheme $settings Light 'persisted Light + Acrylic startup'
        WaitForBackdropOpacity ([IntPtr]$settings.Current.NativeWindowHandle) { param($s) SettingsWindowNavPaneRect $settings $s } Translucent 'persisted Acrylic startup SettingsWindow nav pane (distinct from Mica Alt)'
        WaitForBackdropOpacity ([IntPtr]$settings.Current.NativeWindowHandle) { (HitTestedSettingsTitleBar $settings).Drag } Translucent 'persisted Acrylic startup SettingsWindow title bar'
        CloseSettings $settings
    }

    # 2. Ephemeral CLI overrides never leak into settings.toml when editing an unrelated setting.
    $cliFile = Join-Path $scratch 'cli-isolation\settings.toml'
    $wt = Join-Path $scratch 'wt.json'
    New-Item -ItemType Directory -Path $scratch -Force | Out-Null
    $custom = Get-Content -Raw "$PSScriptRoot/../../../src/Porchlight.Core/Configuration/Catppuccin/mocha.json" | ConvertFrom-Json
    $custom.red = '#123456'
    $custom.cyan = '#117788'
    $custom.brightCyan = '#22CCEE'
    $custom.yellow = '#AA8811'
    $custom.brightYellow = '#FFEE55'
    @{ profiles=@{defaults=@{font=@{}}}; schemes=@($custom) } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $wt

    Invoke-SmokeFixture -SettingsPath $cliFile -FontArguments @("--wt-font=$wt", '--wt-scheme=Catppuccin Mocha', '--face=Consolas, Cascadia Code', '--ss01=1') -BeforeConnect {
        $settings = OpenSettings
        $tint = WaitFor 'tint switch on Appearance page' { FindId TintAppSwitch $settings }
        $tint.GetCurrentPattern([TogglePattern]::Pattern).Toggle()
        [void](WaitFor 'tint enabled' { $tint.GetCurrentPattern([TogglePattern]::Pattern).Current.ToggleState -eq 'On' })
        SelectSettingsPage $settings Terminal
        $preview = WaitForTerminalText TerminalPreviewSample $settings $previewLines
        # Verify chromatic brightening on imported ANSI 1;36 digits ('0123456789') while non-intense 'git' stays normal yellow.
        [void](WaitFor 'imported brightCyan on preview digits and normal yellow on git under Bright' {
            (TextSpanColor $preview '0123456789') -ceq '#22CCEE' -and (TextSpanColor $preview 'git') -ceq '#AA8811'
        })
        SelectIntenseTextStyle $settings None
        [void](WaitFor 'imported normal cyan on preview digits and normal yellow on git under None' {
            (TextSpanColor $preview '0123456789') -ceq '#117788' -and (TextSpanColor $preview 'git') -ceq '#AA8811'
        })
        SelectIntenseTextStyle $settings Bright
        [void](WaitFor 'imported brightCyan restored on preview digits under Bright' {
            (TextSpanColor $preview '0123456789') -ceq '#22CCEE' -and (TextSpanColor $preview 'git') -ceq '#AA8811'
        })
        SelectIntenseTextStyle $settings None
        [void](WaitFor 'imported normal cyan selected before closing offline preview' {
            (TextSpanColor $preview '0123456789') -ceq '#117788'
        })
        CloseSettings $settings
    } -Test {
        SelectSpace core-local Personal $personal t75
        $live = WaitForTerminalText PaneHost $root 'Fixture t75'
        CheckColor t75 '4;1' '#123456' 'to keep imported scheme active during this run'
        [void](WaitFor 'CLI --face active during this run' { (NativeFace $live) -ceq 'Consolas, Cascadia Code' })
    }

    $cliSaved = Get-Content -LiteralPath $cliFile -Raw
    $cliLines = @($cliSaved -split "\r?\n" | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    if (($cliLines -join '|') -cne '[appearance]|tint_app = true|[terminal]|intense_text_style = "none"') {
        throw "Expected only [appearance] tint_app = true and [terminal] intense_text_style = `"none`" in settings.toml (no leaked CLI overrides), got:`n$cliSaved"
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
            $modeSelected.Count -eq 1 -and $modeSelected[0].Current.Name -ceq 'System' -and
                (SelectedBackdrop $settings) -ceq 'Mica Alt' -and
                $tint -eq 'On'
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
                (SelectedIntenseTextStyle $settings) -ceq 'None' -and
                (SelectedScrollbarVisibility $settings) -ceq 'Visible' -and
                $sample.Current.HelpText -ceq 'Blinking Vintage cursor'
        })
        CloseSettings $settings
    }

    # 3. Invalid [terminal] keys isolate only [terminal], warn clearly, fall back to defaults, preserve raw bytes, and keep [appearance] working.
    foreach ($badCase in @(
        @{
            Dir = 'bad-intense'
            Key = 'terminal.intense_text_style'
            Line = 'intense_text_style = "Bright" # wrong casing'
            CheckLive = {
                param($live)
                CursorProbe t75 "`e[1;37mFALLBACK_BRIGHT`e[m`r`n" '' 'to verify Bright fallback on live pane'
                $live = WaitForTerminalText PaneHost $root 'FALLBACK_BRIGHT'
                [void](WaitFor 'live pane fallback to Bright (Mocha brightWhite)' { (TextSpanColor $live 'FALLBACK_BRIGHT') -ceq '#BAC2DE' })
            }
            CheckPreview = {
                param($settings, $preview)
                [void](WaitFor 'broken [terminal] falls back to Bright in picker and preview' {
                    (SelectedIntenseTextStyle $settings) -ceq 'Bright' -and (TextSpanColor $preview 'diff') -ceq '#BAC2DE'
                })
            }
        },
        @{
            Dir = 'bad-copy-on-selection'
            Key = 'terminal.copy_on_selection'
            Line = 'copy_on_selection = "true" # not a boolean'
            CheckPreview = {
                param($settings, $preview)
                [void](WaitFor 'broken [terminal] falls back to Copy on selection Off' {
                    $copy = SettingsToggle $settings CopyOnSelectionSwitch
                    $copy -and $copy.Current.ToggleState -eq 'Off'
                })
            }
        },
        @{
            Dir = 'bad-osc52'
            Key = 'terminal.allow_osc52_clipboard_write'
            Line = "copy_on_selection = true`n" + 'allow_osc52_clipboard_write = "true" # not a boolean'
            CheckPreview = {
                param($settings, $preview)
                if ((SettingsToggle $settings AllowOsc52ClipboardWriteSwitch).Current.ToggleState -ne 'Off' -or (SettingsToggle $settings CopyOnSelectionSwitch).Current.ToggleState -ne 'Off') {
                    throw 'Invalid clipboard permission should reset all of [terminal], including valid Copy on selection'
                }
            }
        },
        @{
            Dir = 'bad-scrollbar'
            Key = 'terminal.scrollbar_visibility'
            Line = 'scrollbar_visibility = "visible" # wrong casing'
            CheckLive = {
                param($live)
                [void](WaitForScrollbarGutter ($live.DocumentRange.GetEnclosingElement()) $true 'live pane fallback (Visible)')
            }
            CheckPreview = {
                param($settings, $preview)
                [void](WaitForScrollbarGutter ($preview.DocumentRange.GetEnclosingElement()) $true 'preview fallback (Visible)' -requireScrollback)
                if ((SelectedScrollbarVisibility $settings) -cne 'Visible') { throw 'Expected [terminal] fallback to Visible scrollbar' }
            }
        }
    )) {
        $badTerminalDir = Join-Path $scratch $badCase.Dir
        New-Item -ItemType Directory -Path $badTerminalDir -Force | Out-Null
        $badTerminalFile = Join-Path $badTerminalDir 'settings.toml'
        $badTerminalBytes = [Text.UTF8Encoding]::new($false).GetBytes("[appearance]`nmode = `"Dark`"`n`n[terminal]`n$($badCase.Line)`n")
        [IO.File]::WriteAllBytes($badTerminalFile, $badTerminalBytes)

        Invoke-SmokeFixture -SettingsPath $badTerminalFile -BeforeConnect {
            [void](WaitFor "SettingsStatus warning naming $($badCase.Key)" {
                $notice = FindId SettingsStatus
                $notice -and !$notice.Current.IsOffscreen -and $notice.Current.Name.Contains($badCase.Key)
            })
        } -Test {
            SelectSpace core-local Personal $personal t75
            $live = WaitForTerminalText PaneHost $root 'Fixture t75'
            if ($badCase.CheckLive) { & $badCase.CheckLive $live }
            $settings = OpenSettings
            [void](WaitFor "valid [appearance] Dark still loaded alongside broken $($badCase.Key)" {
                $picker = FindId ColorModePicker $settings
                if (!$picker) { return }
                $modeSelected = $picker.GetCurrentPattern([SelectionPattern]::Pattern).Current.GetSelection()
                $modeSelected.Count -eq 1 -and $modeSelected[0].Current.Name -ceq 'Dark'
            })
            SelectSettingsPage $settings Terminal
            $preview = WaitForTerminalText TerminalPreviewSample $settings $previewLines
            & $badCase.CheckPreview $settings $preview
            CloseSettings $settings
        }

        $afterBadTerminalBytes = [IO.File]::ReadAllBytes($badTerminalFile)
        if ($afterBadTerminalBytes.Length -ne $badTerminalBytes.Length -or [Linq.Enumerable]::SequenceEqual($badTerminalBytes, $afterBadTerminalBytes) -ne $true) {
            throw "settings.toml with invalid $($badCase.Key) was altered on close"
        }
    }

    # 3b. Invalid appearance.backdrop isolates [appearance], warns clearly, falls back to Mica Alt, preserves raw bytes, and keeps [terminal] working.
    $badBackdropDir = Join-Path $scratch 'bad-backdrop'
    New-Item -ItemType Directory -Path $badBackdropDir -Force | Out-Null
    $badBackdropFile = Join-Path $badBackdropDir 'settings.toml'
    $badBackdropBytes = [Text.UTF8Encoding]::new($false).GetBytes("[appearance]`nmode = `"Dark`"`nbackdrop = `"Mica Alt`" # space-separated label`n`n[terminal]`nscrollbar_visibility = `"Hidden`"`n")
    [IO.File]::WriteAllBytes($badBackdropFile, $badBackdropBytes)
    $systemTheme = ExpectedSystemTheme

    Invoke-SmokeFixture -SettingsPath $badBackdropFile -BeforeConnect {
        [void](WaitFor 'SettingsStatus warning naming appearance.backdrop' {
            $notice = FindId SettingsStatus
            $notice -and !$notice.Current.IsOffscreen -and $notice.Current.Name.Contains('appearance.backdrop')
        })
    } -Test {
        SelectSpace core-local Personal $personal t75
        $live = WaitForTerminalText PaneHost $root 'Fixture t75'
        [void](WaitForScrollbarGutter ($live.DocumentRange.GetEnclosingElement()) $false 'live pane keeps valid [terminal] Hidden scrollbar')
        WaitForMainWindowTheme $systemTheme 'broken [appearance] falls back to System + Mica Alt'
        $settings = OpenSettings
        [void](WaitFor 'broken [appearance] falls back to System and Mica Alt' {
            $picker = FindId ColorModePicker $settings
            if (!$picker) { return }
            $modeSelected = $picker.GetCurrentPattern([SelectionPattern]::Pattern).Current.GetSelection()
            $modeSelected.Count -eq 1 -and $modeSelected[0].Current.Name -ceq 'System' -and
                (SelectedBackdrop $settings) -ceq 'Mica Alt'
        })
        WaitForSettingsWindowTheme $settings $systemTheme 'SettingsWindow falls back to System + Mica Alt'
        SelectSettingsPage $settings Terminal
        $preview = WaitForTerminalText TerminalPreviewSample $settings $previewLines
        [void](WaitForScrollbarGutter ($preview.DocumentRange.GetEnclosingElement()) $false 'preview keeps valid [terminal] Hidden scrollbar')
        if ((SelectedScrollbarVisibility $settings) -cne 'Hidden') { throw 'Expected valid [terminal] Hidden scrollbar alongside broken [appearance]' }
        CloseSettings $settings
    }

    $afterBadBackdropBytes = [IO.File]::ReadAllBytes($badBackdropFile)
    if ($afterBadBackdropBytes.Length -ne $badBackdropBytes.Length -or [Linq.Enumerable]::SequenceEqual($badBackdropBytes, $afterBadBackdropBytes) -ne $true) {
        throw 'settings.toml with invalid appearance.backdrop was altered on close'
    }

    # 4. Malformed settings.toml surfaces a dedicated warning and preserves exact file bytes on close.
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
        WaitForAppTheme $settings (ExpectedSystemTheme) 'malformed settings fallback System mode'
        CloseSettings $settings
    }

    $afterBadBytes = [IO.File]::ReadAllBytes($badFile)
    if ($afterBadBytes.Length -ne $badBytes.Length -or [Linq.Enumerable]::SequenceEqual($badBytes, $afterBadBytes) -ne $true) {
        throw 'Malformed settings.toml bytes were altered on close'
    }

    # 5. Persisted Light mode also applies to both MainWindow and a freshly opened SettingsWindow on startup.
    $lightDir = Join-Path $scratch 'persisted-light'
    New-Item -ItemType Directory -Path $lightDir -Force | Out-Null
    $lightFile = Join-Path $lightDir 'settings.toml'
    [IO.File]::WriteAllText($lightFile, "[appearance]`nmode = `"Light`"`n", [Text.UTF8Encoding]::new($false))

    Invoke-SmokeFixture -SettingsPath $lightFile -Test {
        SelectSpace core-local Personal $personal t75
        CheckColor t75 '4;1' '#D20F39' 'to launch with persisted Light Latte red'
        WaitForMainWindowTheme Light 'persisted Light startup'
        $settings = OpenSettings
        WaitForSettingsWindowTheme $settings Light 'persisted Light startup'
        CloseSettings $settings
    }
} finally {
    if (Test-Path -LiteralPath $scratch) { Remove-Item -LiteralPath $scratch -Recurse -Force }
}
