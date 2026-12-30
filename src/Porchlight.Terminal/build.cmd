@echo off
setlocal
set "host=x64"
rem VsDevCmd's Windows SDK validation is case-sensitive.
if /i "%~1"=="arm64" (
  set "target=arm64"
  set "components=Microsoft.VisualStudio.Component.VC.Tools.ARM64"
) else if /i "%~1"=="x64" (
  set "target=x64"
  rem On ARM64 the ARM64EC component also installs the x64 cross toolset.
  set "components=Microsoft.VisualStudio.Component.VC.Tools.x86.x64 Microsoft.VisualStudio.Component.VC.Tools.ARM64EC"
) else (
  echo Unsupported MSVC target "%~1".
  exit /b 1
)
set "vswhere=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe"
set "install="
for /f "usebackq delims=" %%v in (`"%vswhere%" -latest -products * -requiresAny -requires %components% -property installationPath`) do set "install=%%v"
if not defined install (
  echo Install the Visual Studio MSVC %target% desktop tools and Windows SDK.
  exit /b 1
)
set /p "toolsVersion="<"%install%\VC\Auxiliary\Build\Microsoft.VCToolsVersion.default.txt" || exit /b 1
if /i "%~2"=="ARM64" if exist "%install%\VC\Tools\MSVC\%toolsVersion%\bin\HostARM64\%target%\cl.exe" set "host=arm64"
call "%install%\Common7\Tools\VsDevCmd.bat" -no_logo -arch=%target% -host_arch=%host% || exit /b 1
pushd "%~3" || exit /b 1
set "options=/nologo /O2 /MT /EHsc /std:c++20 /utf-8 /W4 /WX"
set "tests=%~dp0..\..\tests\Porchlight.Terminal.Tests"
set "libs=dwrite.lib d3d11.lib dxgi.lib d2d1.lib ole32.lib windowscodecs.lib zlib.lib"
if "%~7"=="tests" (
  cl %options% /I"%~dp0." "%tests%\SurfaceTests.cpp" "%tests%\RenderTests.cpp" "%~4\Porchlight.Terminal.lib" ole32.lib /Fe:"%~4\SurfaceTests.exe" || exit /b 1
  cl %options% /I"%~dp0." /DPT_BUILD "%tests%\GraphicsTests.cpp" Surface.obj Snapshot.obj Images.obj WicPng.obj Graphics.obj Target.obj Renderer.obj "%~5\lib\ghostty-vt.lib" %libs% /Fe:"%~4\GraphicsTests.exe"
) else (
  rem Static checksums and inflate only. WIC is the sole PNG codec.
  cl /nologo /c /MT /O2 /W3 /WX /DZLIB_CONST "%~6\adler32.c" "%~6\crc32.c" "%~6\inflate.c" "%~6\inffast.c" "%~6\inftrees.c" "%~6\zutil.c" || exit /b 1
  lib /nologo /OUT:zlib.lib adler32.obj crc32.obj inflate.obj inffast.obj inftrees.obj zutil.obj || exit /b 1
  cl %options% /LD /DZLIB_CONST /I"%~6" /I"%~5\include" "%~dp0Surface.cpp" "%~dp0Snapshot.cpp" "%~dp0Images.cpp" "%~dp0WicPng.cpp" "%~dp0Graphics.cpp" "%~dp0Target.cpp" "%~dp0Renderer.cpp" "%~dp0Platform.cpp" "%~5\lib\ghostty-vt.lib" %libs% /link /IMPLIB:"%~4\Porchlight.Terminal.lib" /OUT:"%~4\Porchlight.Terminal.dll"
)
exit /b %errorlevel%
