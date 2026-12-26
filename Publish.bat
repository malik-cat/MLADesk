@echo off
setlocal EnableExtensions
cd /d "%~dp0"

if not defined DOTNET set "DOTNET=dotnet"
set "PROJECT=MLADesk.Client\MLADesk.csproj"
set "OUT=%~dp0Release_Portable"
set "STAGE=%~dp0Release_Portable_build"

echo Building portable single-file MLADesk.exe...
if exist "%STAGE%" rmdir /s /q "%STAGE%"

"%DOTNET%" publish "%PROJECT%" -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:IncludeAllContentForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:AssemblyName=MLADesk -p:DebugType=None -p:DebugSymbols=false -o "%STAGE%"
if errorlevel 1 goto :fail

if not exist "%STAGE%\MLADesk.exe" (
    echo ERROR: MLADesk.exe was not produced.
    goto :fail
)

if exist "%OUT%\MLADesk.exe" (
    del /f /q "%OUT%\MLADesk.exe" 2>nul
    if exist "%OUT%\MLADesk.exe" (
        echo ERROR: Release_Portable\MLADesk.exe is running. Close MLADesk.exe and run Publish.bat again.
        goto :fail
    )
)

if exist "%OUT%" rmdir /s /q "%OUT%"
move "%STAGE%" "%OUT%" >nul

for /f "delims=" %%F in ('dir /b /a "%OUT%"') do (
    if /I not "%%~nxF"=="MLADesk.exe" (
        echo ERROR: Unexpected file in portable output: %%F
        goto :fail
    )
)

echo.
echo Portable build complete:
echo   %OUT%\MLADesk.exe
dir "%OUT%\MLADesk.exe"
exit /b 0

:fail
echo.
echo Publish failed. Close any running MLADesk.exe, install the .NET 8 SDK, and make sure "dotnet" is on PATH.
exit /b 1
