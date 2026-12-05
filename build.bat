@echo off
setlocal
cd /d "%~dp0"
title DITAP build

where dotnet >nul 2>nul
if errorlevel 1 goto nosdk

dotnet --list-sdks | findstr /b "8. 9. 10." >nul
if errorlevel 1 goto nosdk

:checkrunning
set RUNNING=
tasklist /fi "imagename eq DITAP.exe" 2>nul | find /i "DITAP.exe" >nul
if not errorlevel 1 set RUNNING=1
tasklist /fi "imagename eq DynamicIsland.exe" 2>nul | find /i "DynamicIsland.exe" >nul
if not errorlevel 1 set RUNNING=1
if not defined RUNNING goto notrunning
echo.
echo DITAP (or old Dynamic Island) is running. Close it first:
echo   right-click on the island or the dock - Exit
echo Then press any key here.
pause >nul
goto checkrunning
:notrunning

rem keep user settings between updates
if exist "dist\settings.json" copy /y "dist\settings.json" "settings.backup.json" >nul

echo Building DITAP.exe ... (first time takes 1-3 minutes)
echo Log: %~dp0build.log
if exist dist rmdir /s /q dist

dotnet publish DITAP.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -o dist > build.log 2>&1

if not exist "dist\DITAP.exe" goto failed
if exist "settings.backup.json" copy /y "settings.backup.json" "dist\settings.json" >nul

echo.
echo DONE: %~dp0dist\DITAP.exe
start "" explorer "%~dp0dist"
start "" "%~dp0dist\DITAP.exe"
timeout /t 5
exit /b 0

:failed
echo.
echo BUILD FAILED. build.log will open now - please send its contents.
start "" notepad "%~dp0build.log"
pause
exit /b 1

:nosdk
echo .NET 8 SDK not found. Opening download page...
echo Install ".NET SDK 8.0" (x64), then run build.bat again.
echo (Note: ".NET Runtime" is not enough, you need the SDK.)
start "" https://dotnet.microsoft.com/download/dotnet/8.0
pause
exit /b 1
