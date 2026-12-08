#requires -Version 7.0
[CmdletBinding()]
param([ValidateSet('ARM64','x64')][string]$Platform = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture)
$ErrorActionPreference = 'Stop'

$install = Join-Path $env:LOCALAPPDATA 'Programs\Porchlight'
$exe = Join-Path $install 'Porchlight.exe'
$project = Join-Path $PSScriptRoot 'src\Porchlight.App\Porchlight.App.csproj'
dotnet build $project -c Release "-p:Platform=$Platform"
if ($LASTEXITCODE -ne 0) { throw 'Porchlight Release build failed.' }
$output = dotnet msbuild $project -nologo -p:Configuration=Release "-p:Platform=$Platform" -getProperty:TargetDir
if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath (Join-Path $output 'Porchlight.exe') -PathType Leaf)) {
    throw 'Could not locate the Release build.'
}

if (Get-Process -Name Porchlight -ErrorAction SilentlyContinue | Where-Object Path -eq $exe) {
    throw 'Close the installed Porchlight window before updating. Debug windows can stay open.'
}
if (Test-Path -LiteralPath $install) { Remove-Item -LiteralPath $install -Recurse -Force }
New-Item -ItemType Directory -Force -Path $install | Out-Null
Get-ChildItem -LiteralPath $output -Force | Copy-Item -Destination $install -Recurse -Force

$link = Join-Path ([Environment]::GetFolderPath('Programs')) 'Porchlight.lnk'
$shortcut = (New-Object -ComObject WScript.Shell).CreateShortcut($link)
$shortcut.TargetPath = $exe
$shortcut.WorkingDirectory = $install
$shortcut.Save()
Write-Host "Installed $exe. Open Porchlight from Start."
