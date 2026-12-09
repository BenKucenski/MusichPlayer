@echo off
setlocal
title Musich Player - uninstall
set "DEST=%~1"
if "%DEST%"=="" set "DEST=%LOCALAPPDATA%\Programs\MusichPlayer"

tasklist /fi "imagename eq MusichPlayer.exe" 2>nul | find /i "MusichPlayer.exe" >nul
if not errorlevel 1 (
    echo  Musich Player is running. Close it and run this again.
    if not defined NOPAUSE pause
    exit /b 1
)

if exist "%DEST%\MusichPlayer.exe" rmdir /s /q "%DEST%"
powershell -NoProfile -ExecutionPolicy Bypass -Command "Remove-Item -LiteralPath ([IO.Path]::Combine([Environment]::GetFolderPath('Programs'),'Musich Player.lnk')) -ErrorAction SilentlyContinue"

echo.
echo  Musich Player was removed.
echo  Your library, offline songs and settings are still in %LOCALAPPDATA%\MusichPlayer.
echo  Delete that folder too if you want them gone.
echo.
if not defined NOPAUSE pause
exit /b 0
