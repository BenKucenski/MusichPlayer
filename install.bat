@echo off
setlocal
title Musich Player - build and install
cd /d "%~dp0"

rem Builds Musich Player from this folder's source and installs it for the current user.
rem Optional: install.bat "D:\Some\Folder"  installs there instead.
set "DEST=%~1"
if "%DEST%"=="" set "DEST=%LOCALAPPDATA%\Programs\MusichPlayer"

echo.
echo  Musich Player will be built from source and installed to:
echo    %DEST%
echo.

where dotnet >nul 2>nul
if errorlevel 1 goto :nosdk
set "HAVE10="
for /f "delims=" %%v in ('dotnet --list-sdks 2^>nul') do (
    echo %%v | findstr /b /c:"10." >nul && set "HAVE10=1"
)
if not defined HAVE10 goto :nosdk

rem Stop a running copy so its files can be replaced.
tasklist /fi "imagename eq MusichPlayer.exe" 2>nul | find /i "MusichPlayer.exe" >nul
if not errorlevel 1 (
    echo  Musich Player is running. Please close it, then press any key to continue.
    if not defined NOPAUSE pause >nul
)

echo  Building (the first build downloads packages, so it can take a minute)...
echo.
dotnet publish "src\Musich.App\Musich.App.csproj" -c Release -r win-x64 --self-contained false -o "%DEST%" --nologo -v minimal
if errorlevel 1 goto :failed

echo.
echo  Adding a Start menu shortcut...
powershell -NoProfile -ExecutionPolicy Bypass -Command "$s=(New-Object -ComObject WScript.Shell).CreateShortcut([IO.Path]::Combine([Environment]::GetFolderPath('Programs'),'Musich Player.lnk')); $s.TargetPath=[IO.Path]::Combine($env:DEST,'MusichPlayer.exe'); $s.WorkingDirectory=$env:DEST; $s.Save()"
if errorlevel 1 echo  (The shortcut could not be created. You can still run MusichPlayer.exe from the install folder.)

echo.
echo  Done. Musich Player is installed. Your library and settings are kept in
echo  %LOCALAPPDATA%\MusichPlayer and are not touched by installing or updating.
echo.
if not defined NOPAUSE (
    choice /c YN /m " Start Musich Player now"
    if not errorlevel 2 start "" "%DEST%\MusichPlayer.exe"
)
exit /b 0

:nosdk
echo  The .NET 10 SDK is required to build Musich Player, and it was not found.
echo  Install it from https://dotnet.microsoft.com/download/dotnet/10.0 (choose the SDK),
echo  then run this file again.
echo.
if not defined NOPAUSE pause
exit /b 1

:failed
echo.
echo  The build failed. The messages above say why. Nothing was installed.
echo.
if not defined NOPAUSE pause
exit /b 1
