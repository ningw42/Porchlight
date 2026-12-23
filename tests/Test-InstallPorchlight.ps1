#requires -Version 7.4
# Run the real installer against a disposable tree. Keep the build, Start menu and app launch private.
$ErrorActionPreference = 'Stop'
$installer = Join-Path $PSScriptRoot '..\Install-Porchlight.ps1'
$temp = [IO.Directory]::CreateTempSubdirectory('porchlight-install-').FullName
$build = Join-Path $temp 'build'
$target = Join-Path $temp 'Programs\Porchlight'
$installedExe = Join-Path $target 'Porchlight.exe'
$shell = [pscustomobject]@{ TargetPath = ''; WorkingDirectory = ''; Launches = 0 }
$shell | Add-Member ScriptMethod CreateShortcut { $this }
$shell | Add-Member ScriptMethod Save {}

function dotnet {
    Set-Variable -Scope 1 -Name LASTEXITCODE -Value 0
    if ($args[0] -eq 'msbuild') { $build }
}

function New-Object($ComObject) {
    if ($ComObject -ne 'WScript.Shell') { throw "Unexpected COM object: $ComObject" }
    $shell
}

function Start-Process($FilePath, $ArgumentList) {
    if ($FilePath -ne 'explorer.exe' -or $ArgumentList -notlike '*Porchlight.lnk*') { throw 'Unexpected launch.' }
    $shell.Launches++
}

function Get-Process($Name) {
    if ($Name -eq 'Porchlight' -and $shell.Launches) { [pscustomobject]@{ Path = $shell.TargetPath } }
}

$originalLocal = $env:LOCALAPPDATA
$originalDirectory = [Environment]::CurrentDirectory
try {
    $env:LOCALAPPDATA = $temp
    New-Item -ItemType Directory -Path $build | Out-Null
    $source = Join-Path $build 'Porchlight.exe'
    [IO.File]::WriteAllText($source, 'old')
    $font = Join-Path $PSScriptRoot '../src/Porchlight.Core/ProgramIcons/Generated/PorchlightProgramIcons.ttf'
    $assets = New-Item -ItemType Directory -Path (Join-Path $build 'Assets')
    Copy-Item -LiteralPath $font -Destination $assets.FullName

    # Never clear the contents of another directory through a junction at the install path.
    New-Item -ItemType Directory -Path (Split-Path $target) | Out-Null
    New-Item -ItemType Junction -Path $target -Target $build | Out-Null
    try { & $installer; throw 'Expected a linked install directory to be rejected.' }
    catch { if ($_.Exception.Message -notlike 'Refusing to clear a linked install directory:*') { throw } }
    Remove-Item -LiteralPath $target -Force

    & $installer
    if ($shell.Launches -ne 0) { throw 'Install without -Restart launched Porchlight.' }

    # A terminal can retain this working directory even after the installed window exits.
    [Environment]::CurrentDirectory = $target
    [IO.File]::WriteAllText($source, 'new')
    $lock = [IO.File]::OpenRead($installedExe)
    try {
        try { & $installer -Restart; throw 'Expected a locked file to block the update.' }
        catch [IO.IOException] { if ($shell.Launches) { throw 'Launched after failed cleanup.' } }
    } finally { $lock.Dispose() }

    $stale = New-Item -ItemType Directory -Path (Join-Path $target 'obsolete')
    $file = New-Item -ItemType File -Path (Join-Path $stale.FullName 'old.dll')
    $file.Attributes = 'Hidden, ReadOnly'
    & $installer -Restart
    if ([IO.File]::ReadAllText($installedExe) -ne 'new' -or (Test-Path -LiteralPath $stale.FullName)) {
        throw 'The update did not replace all installed contents.'
    }
    $installedFont = Join-Path $target 'Assets/PorchlightProgramIcons.ttf'
    if ((Get-FileHash $installedFont).Hash -ne (Get-FileHash $font).Hash) { throw 'Missing or damaged program icon font.' }
    if ($shell.TargetPath -ne $installedExe -or $shell.WorkingDirectory -ne $target) { throw 'Incorrect shortcut.' }
    if ($shell.Launches -ne 1) { throw 'A retry with -Restart must launch once even when Porchlight is already closed.' }
} finally {
    [Environment]::CurrentDirectory = $originalDirectory
    $env:LOCALAPPDATA = $originalLocal
    Remove-Item -LiteralPath $temp -Recurse -Force
}
