using namespace System.Windows.Automation

# Leave the supplied installation untouched. Start in Browse so the first attach is ours.
$source = Split-Path $exePath
$copy = Join-Path ([IO.Path]::GetTempPath()) ('porchlight-recovery-' + [guid]::NewGuid().ToString('N'))
[void](New-Item $copy -ItemType Directory)
try {
    Get-ChildItem -LiteralPath $source -Exclude Porchlight.NativeFeatures.dll | Copy-Item -Destination $copy -Recurse
    $exePath = Join-Path $copy 'Porchlight.exe'
    $Startup = 'Browse'
    Assert-NotificationRegistrationUnchanged $exePath {
        Invoke-SmokeFixture -Test {
            $tab = Find-TerminalItem (FindId TerminalTabs) $viewer.Id $localWork.t74
            $tab.GetCurrentPattern([SelectionItemPattern]::Pattern).Select()
            [void](WaitFor 'missing native helper reported and selection cleared' {
                (FindId Status).Current.Name -like '*Could not host the terminal*' -and (TabsMatch $localWork.Values '')
            })
            Copy-Item (Join-Path $source 'Porchlight.NativeFeatures.dll') $copy
            CommitTerminal $localWork t74 # Same window, same gateway; closing must still complete normally.
        }
    }
} finally { Remove-Item -LiteralPath $copy -Recurse -Force }
