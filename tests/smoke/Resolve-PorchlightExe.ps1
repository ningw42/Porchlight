param([string]$Platform, [string]$Configuration)
$rid = 'win-' + $Platform.ToLowerInvariant()
(Resolve-Path -LiteralPath "$PSScriptRoot/../../src/Porchlight.App/bin/$Platform/$Configuration/net10.0-windows10.0.26100.0/$rid/Porchlight.exe" -ErrorAction Stop).Path
