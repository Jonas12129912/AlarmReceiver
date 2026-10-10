@echo off
rem AlarmReceiver installieren bzw. aktualisieren: fordert Administratorrechte an und startet install.ps1.
rem Parameter werden durchgereicht, z. B. install.cmd -Rollback
net session >nul 2>&1
if errorlevel 1 (
  if "%~1"=="" (
    powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
  ) else (
    powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -ArgumentList '%*' -Verb RunAs"
  )
  exit /b
)
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0install.ps1" %*
pause
