@echo off
setlocal
set "target=%~3"
set "osArchitecture=%~4"
set "component="
if /i "%target%"=="arm64" set "component=Microsoft.VisualStudio.Component.VC.Tools.ARM64"
if /i "%target%"=="x64" set "component=Microsoft.VisualStudio.Component.VC.Tools.x86.x64"
if not defined component (
  echo Unsupported target "%target%". Use ARM64 or x64.
  exit /b 1
)
set "install="
set "vswhere=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe"
for /f "usebackq delims=" %%v in (`"%vswhere%" -latest -products * -requires %component% -property installationPath`) do set "install=%%v"
if not defined install (
  echo Install the Visual Studio MSVC %target% desktop tools and Windows SDK 10.0.26100.
  exit /b 1
)
set /p "toolsVersion="<"%install%\VC\Auxiliary\Build\Microsoft.VCToolsVersion.default.txt" || exit /b 1
set "host=x64"
if /i "%osArchitecture%"=="ARM64" if exist "%install%\VC\Tools\MSVC\%toolsVersion%\bin\HostARM64\%target%\cl.exe" set "host=arm64"
call "%install%\Common7\Tools\VsDevCmd.bat" -no_logo -arch=%target% -host_arch=%host% >nul || exit /b 1
pushd "%~1" || exit /b 1
cppwinrt @projection.rsp -output generated || exit /b 1
cl /nologo /O2 /MT /EHsc /bigobj /std:c++20 /Igenerated /LD @sources.rsp /link /MACHINE:%target% /IMPLIB:NativeFeatures.lib /OUT:"%~2" windowsapp.lib
exit /b %errorlevel%
