@echo off
title Uninstall Wifi Send
taskkill /im WifiSend.exe /f >nul 2>&1
set "EXE=%LOCALAPPDATA%\WifiSend\WifiSend.exe"
if exist "%EXE%" (
  "%EXE%" --uninstall
  powershell -NoProfile -Command "try { Start-Process -FilePath (Join-Path $env:LOCALAPPDATA 'WifiSend\WifiSend.exe') -ArgumentList '--remove-firewall' -Verb RunAs -Wait } catch {}"
)
rmdir /s /q "%LOCALAPPDATA%\WifiSend" >nul 2>&1
echo Wifi Send has been removed.
pause
