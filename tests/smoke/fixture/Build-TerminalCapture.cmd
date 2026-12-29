@echo off
setlocal
set "arch=x64"
set "component=Microsoft.VisualStudio.Component.VC.Tools.x86.x64"
if /i "%PROCESSOR_ARCHITECTURE%"=="ARM64" (
  set "arch=arm64"
  set "component=Microsoft.VisualStudio.Component.VC.Tools.ARM64"
)
set "vswhere=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe"
set "install="
for /f "usebackq delims=" %%v in (`"%vswhere%" -latest -products * -requires %component% -property installationPath`) do set "install=%%v"
if not defined install exit /b 1
call "%install%\Common7\Tools\VsDevCmd.bat" -no_logo -arch=%arch% -host_arch=%arch% || exit /b 1
pushd "%~1" || exit /b 1
cl /nologo /EHsc /O2 /std:c++20 /W4 /WX "%~dp0TerminalCapture.cpp" d3d11.lib dwmapi.lib windowsapp.lib user32.lib
exit /b %errorlevel%
