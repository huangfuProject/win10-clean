@echo off
rem ===========================================================================
rem  Win10 Clean - build the installer
rem  1. publish the app and the service as self-contained win-x64
rem  2. compile installer\Win10Clean.iss with Inno Setup
rem  Output: artifacts\installer\Win10Clean-Setup-<version>.exe
rem
rem  Usage: build-installer.cmd [dotnet.exe] [ISCC.exe]
rem ===========================================================================
setlocal
set "DOTNET=%~1"
if "%DOTNET%"=="" set "DOTNET=dotnet"
set "ISCC=%~2"
if "%ISCC%"=="" set "ISCC=%LOCALAPPDATA%\Programs\Inno Setup 7\ISCC.exe"

rem The .NET SDK is often installed in the user profile without being on PATH.
if "%DOTNET%"=="dotnet" (
    where dotnet >nul 2>&1
    if errorlevel 1 if exist "%USERPROFILE%\.dotnet\dotnet.exe" set "DOTNET=%USERPROFILE%\.dotnet\dotnet.exe"
)

if not exist "%ISCC%" (
    echo [error] Inno Setup compiler not found: %ISCC%
    echo         Install Inno Setup 7 or pass the path to ISCC.exe as the second argument.
    exit /b 1
)

pushd "%~dp0.."
set DOTNET_CLI_TELEMETRY_OPTOUT=1
set DOTNET_NOLOGO=1

echo [1/3] publishing Win10Clean.App ...
"%DOTNET%" publish src\Win10Clean.App -c Release -r win-x64 --self-contained -o artifacts\publish\App
if errorlevel 1 goto :failed

echo [2/3] publishing Win10Clean.Service ...
"%DOTNET%" publish src\Win10Clean.Service -c Release -r win-x64 --self-contained -o artifacts\publish\Service
if errorlevel 1 goto :failed

echo [3/3] compiling the installer ...
"%ISCC%" installer\Win10Clean.iss
if errorlevel 1 goto :failed

echo.
echo Done. The installer is in artifacts\installer.
popd
exit /b 0

:failed
echo.
echo [error] build failed, see the output above.
popd
exit /b 1
