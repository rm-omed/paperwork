@echo off
setlocal
cd /d "%~dp0"
if not defined PAPERWORK_PYTHON if not exist ".venv\Lib\site-packages\pypdfium2" (
    if exist "bin\paperwork-python.path" set /p PAPERWORK_PYTHON=<"bin\paperwork-python.path"
    if not defined PAPERWORK_PYTHON for /f "usebackq delims=" %%P in (`powershell.exe -NoProfile -Command "Get-AppxPackage -Name 'OpenAI.CodexPrimaryRuntime*' -ErrorAction SilentlyContinue | ForEach-Object { Join-Path $_.InstallLocation 'dependencies\python\python.exe' } | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1"`) do set "PAPERWORK_PYTHON=%%P"
)
set "DOTNET_CLI_HOME=%~dp0tmp\dotnet"
set "DOTNET_CLI_TELEMETRY_OPTOUT=1"
set "DOTNET_GENERATE_ASPNET_CERTIFICATE=false"
dotnet build Paperwork.csproj --nologo -c Release
if errorlevel 1 (
    echo.
    echo Paperwork could not build. Install the .NET 10 SDK and try again.
    pause
    exit /b 1
)
start "" "%~dp0bin\Release\net10.0-windows\Paperwork.exe"
