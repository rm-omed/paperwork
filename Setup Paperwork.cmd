@echo off
setlocal
cd /d "%~dp0"
where py >nul 2>&1
if errorlevel 1 (
    python -m venv ".venv"
) else (
    py -3 -m venv ".venv"
)
if errorlevel 1 (
    echo Install Python 3.12 or newer with the Windows installer and try again.
    pause
    exit /b 1
)
".venv\Scripts\python.exe" -m pip install -r "engine\requirements.txt"
if errorlevel 1 (
    echo Could not install the processing libraries. Check the pip error above.
    pause
    exit /b 1
)
set "PAPERWORK_PYTHON=%~dp0.venv\Scripts\python.exe"
call "%~dp0Launch Paperwork.cmd"
