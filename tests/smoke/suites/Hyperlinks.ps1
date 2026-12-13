using namespace System.IO.Pipes
using namespace System.Windows.Automation

. "$PSScriptRoot/../fixture/TerminalProbes.ps1"

function Digest([string]$text) {
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($text)))
}
function CheckActivation($address, $link, $expected, $command = 'open', [switch]$plain) {
    $render = if ($plain) { $link } else { "`e]8;;$link`aA different label`e]8;;`a" }
    # Clear scrollback and park the real VT cursor inside the link, not at its end.
    CursorProbe $address "`e[3J`e[2J`e[H$render`e[1;2H`e[5n" "`e[0n" 'to render the fixture link'
    $writer.WriteLine($command)
    $response = $reader.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(10)).GetAwaiter().GetResult()
    $shell = if ($null -eq $expected) { '-' } else { Digest $expected }
    if ($response -cne "$(Digest $link) $shell") { throw "Unexpected activation or shell result for $address ($command)" }
}
function CheckUnchanged($machine, $terminals, $address) {
    CheckScope $machine Work $terminals $address
    if (!(FindId SettingsButton).Current.HasKeyboardFocus -or (FindId ActivateNotice) -or
        ((Test-Path $notices) -and (Get-Item $notices).Length)) { throw 'Activation changed focus or posted a notice' }
}

$dir = [IO.Directory]::CreateTempSubdirectory('porchlight-links-')
$driver = 'porchlight-links-' + [guid]::NewGuid().ToString('N')
$control = [NamedPipeServerStream]::new($driver, 'InOut', 1, 'Byte', 'Asynchronous,CurrentUserOnly')
try {
    $ready = $control.WaitForConnectionAsync()
    $scratch = Join-Path $dir.FullName 'one file.txt'
    [IO.File]::WriteAllText($scratch, '')
    $file = ([uri]::new($scratch)).AbsoluteUri
    $web = 'https://example.test/osc8'
    $plain = 'http://example.test/detected'
    $notices = Join-Path $dir.FullName 'notices.jsonl'
    $Startup = 'Default'
    Invoke-SmokeFixture -NotificationLog $notices -ChildEnvironment @{ PORCHLIGHT_HYPERLINK_FIXTURE=$driver } -Test {
        if (!$ready.Wait(3000)) { throw 'Use the HyperlinkFixture build: no private activation driver connected.' }
        $reader = [IO.StreamReader]::new($control)
        $writer = [IO.StreamWriter]::new($control); $writer.AutoFlush = $true
        (FindId SettingsButton).SetFocus()
        CheckActivation t74 $web $web
        CheckActivation t74 $plain $plain -plain
        CheckActivation t74 $file $scratch
        CheckActivation t74 'mailto:fixture@example.test' $null
        CheckActivation t74 $web $web fail
        CheckUnchanged core-local $localWork t74

        # Retire the pane in the activation turn, before the queued UI delivery can open the link.
        AuthorizeAttach t76
        CheckActivation t74 $web $null retire
        CheckUnchanged core-local $localWork t76

        (Pattern MachineGroup-core-studio ([ExpandCollapsePattern]::Pattern)).Expand()
        SelectSpace core-studio Work $remoteWork core-studio/t74
        (FindId SettingsButton).SetFocus()
        CheckActivation core-studio/t74 $web $web
        CheckActivation core-studio/t74 $plain $plain -plain
        CheckActivation core-studio/t74 $file $null
        CheckUnchanged core-studio $remoteWork core-studio/t74
    }
} finally { $control.Dispose(); $dir.Delete($true) }
