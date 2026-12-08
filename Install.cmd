@echo off
setlocal
title Install Wifi Send
set "SRC=%~dp0"
set "DEST=%LOCALAPPDATA%\WifiSend"
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" (
  echo Could not find the .NET Framework 4 compiler that ships with Windows.
  pause
  exit /b 1
)

echo Building Wifi Send...
if not exist "%DEST%" mkdir "%DEST%"
taskkill /im WifiSend.exe /f >nul 2>&1
"%CSC%" /nologo /target:winexe /optimize+ /out:"%DEST%\WifiSend.exe" /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll "%SRC%WifiSend.cs"
if errorlevel 1 (
  echo Build failed.
  pause
  exit /b 1
)

echo Adding "Wifi send" to the right-click menu...
"%DEST%\WifiSend.exe" --install

echo Allowing your phone through the firewall (click Yes on the Windows prompt)...
powershell -NoProfile -Command "try { Start-Process -FilePath (Join-Path $env:LOCALAPPDATA 'WifiSend\WifiSend.exe') -ArgumentList '--firewall' -Verb RunAs -Wait } catch { Write-Host 'Skipped. Windows will ask about the firewall the first time you send instead.' }"

echo.
echo Done. Right-click any file or folder and choose "Wifi send".
echo On Windows 11 it is under "Show more options" (or hold Shift while right-clicking).
echo Right-click an empty spot on the desktop and choose "Wifi receive from phone" to get files from your phone.
echo.
pause
