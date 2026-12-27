@echo off
setlocal
for %%I in ("%~dp0..\..") do set "runner=%%~fI\.tools\reminders-py\Scripts\pythonw.exe"
if not exist "%runner%" (
    echo Run pwsh -NoProfile -File "%~dp0Install.ps1" first.
    pause
    exit /b 1
)
if /i "%~1"=="--recheck-saved" (
    start "" "%runner%" -I -B "%~dp0window.py" --recheck-saved
) else (
    start "" "%runner%" -I -B "%~dp0window.py"
)
