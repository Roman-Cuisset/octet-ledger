@echo off
setlocal
set "architecture="
set "component="
if "%~1"=="win-x64" set "architecture=x64"
if "%~1"=="win-x64" set "component=Microsoft.VisualStudio.Component.VC.Tools.x86.x64"
if "%~1"=="win-arm64" set "architecture=x64_arm64"
if "%~1"=="win-arm64" if /i "%PROCESSOR_ARCHITECTURE%"=="ARM64" set "architecture=arm64"
if "%~1"=="win-arm64" set "component=Microsoft.VisualStudio.Component.VC.Tools.ARM64"
if not defined architecture exit /b 2

rem Allow LLVM-MinGW as a cross-compiler on a machine without the MSVC target tools.
if defined OCTETLEDGER_CLANG (
    if "%~1"=="win-arm64" set "triple=aarch64-w64-windows-gnu"
    if "%~1"=="win-x64" set "triple=x86_64-w64-windows-gnu"
    goto clang
)

for /f "usebackq delims=" %%i in (`"%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products * -requires %component% -property installationPath`) do set "vs=%%i"
if not defined vs (
    echo The Visual C++ %component% build tools are required for %~1. 1>&2
    exit /b 1
)
call "%vs%\VC\Auxiliary\Build\vcvarsall.bat" %architecture% >nul
if errorlevel 1 exit /b 1
pushd "%~2" || exit /b 1
cl.exe /nologo /W4 /WX /O1 /GS- /Zl /c "%~dp0launcher.c" /Folinker-input.obj && link.exe /nologo /subsystem:windows /entry:LauncherMain /nodefaultlib /Brepro /out:collector-launcher.exe linker-input.obj kernel32.lib shell32.lib
set "result=%errorlevel%"
popd
exit /b %result%

:clang
"%OCTETLEDGER_CLANG%" --target=%triple% -Wall -Wextra -Werror -Os -fno-stack-protector -nostdlib -Wl,--subsystem,windows,--entry,LauncherMain -o "%~2\collector-launcher.exe" "%~dp0launcher.c" -lkernel32 -lshell32
exit /b %errorlevel%
