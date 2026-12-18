#requires -Version 7.4
[CmdletBinding()]
param(
    [ValidateSet('ARM64','x64')][string]$Platform = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture,
    [switch]$Restart
)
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

$directory = New-Item -ItemType Directory -Force -Path $install
if ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint) {
    throw "Refusing to clear a linked install directory: $install"
}

$running = @(Get-Process -Name Porchlight -ErrorAction SilentlyContinue | Where-Object Path -eq $exe)
if ($running.Count -gt 0) {
    if (!$Restart) {
        throw 'Close the installed Porchlight window before updating, or pass -Restart. Debug windows can stay open.'
    }
    foreach ($proc in $running) {
        try {
            $deadline = [DateTime]::UtcNow.AddSeconds(6)
            while (!$proc.HasExited -and [DateTime]::UtcNow -lt $deadline) {
                $proc.Refresh()
                if ($proc.MainWindowHandle -ne 0) { [void]$proc.CloseMainWindow() }
                if ($proc.WaitForExit(500)) { break }
            }
            if (!$proc.HasExited) {
                try { $proc.Kill() } catch { if (!$proc.HasExited) { throw } }
                if (!$proc.WaitForExit(5000)) {
                    throw "Installed Porchlight (PID $($proc.Id)) did not exit."
                }
            }
        } finally {
            $proc.Dispose()
        }
    }
}
# A terminal can keep this directory as its working directory after Porchlight exits.
$deadline = [DateTime]::UtcNow.AddSeconds(5)
while ($true) {
    try {
        Get-ChildItem -LiteralPath $install -Force | Remove-Item -Recurse -Force
        break
    } catch {
        if ([DateTime]::UtcNow -ge $deadline) { throw }
        Start-Sleep -Milliseconds 300
    }
}
Get-ChildItem -LiteralPath $output -Force | Copy-Item -Destination $install -Recurse -Force

$link = Join-Path ([Environment]::GetFolderPath('Programs')) 'Porchlight.lnk'
$shortcut = (New-Object -ComObject WScript.Shell).CreateShortcut($link)
$shortcut.TargetPath = $exe
$shortcut.WorkingDirectory = $install
$shortcut.Save()

# A previous install attempt may already have closed the app.
if ($Restart) {
    $waitStarted = {
        $deadline = [DateTime]::UtcNow.AddSeconds(5)
        while ([DateTime]::UtcNow -lt $deadline) {
            if (Get-Process -Name Porchlight -ErrorAction SilentlyContinue | Where-Object Path -eq $exe) { return $true }
            Start-Sleep -Milliseconds 100
        }
        return $false
    }
    Start-Process -FilePath explorer.exe -ArgumentList "`"$link`""
    if (!(& $waitStarted)) {
        Start-Process -FilePath $exe -WorkingDirectory $install
        if (!(& $waitStarted)) { throw "Installed $exe, but could not verify startup. Open Porchlight from Start." }
    }
    $action = if ($running.Count) { 'restarted' } else { 'started' }
    Write-Host "Installed $exe and $action Porchlight."
    return
}
Write-Host "Installed $exe. Open Porchlight from Start."
