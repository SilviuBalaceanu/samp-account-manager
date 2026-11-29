@echo off
setlocal
set "APPDIR=%~dp0src\SampAccountManager.WPF\bin\Release\net8.0-windows"
set "EXE=%APPDIR%\SampAccountManager.exe"

if not exist "%EXE%" (
    echo [EROARE] Aplicatia nu este compilata.
    echo Ruleaza mai intai:
    echo   cargo build --release  ^(in src\SampHeadlessClient^)
    echo   dotnet build src\SampAccountManager.WPF\SampAccountManager.WPF.csproj -c Release
    pause
    exit /b 1
)

rem VPN-ul (WireGuard) cere privilegii de Administrator: self-elevare
net session >nul 2>&1
if %errorlevel% neq 0 (
    echo Solicit privilegii de Administrator pentru tunelurile WireGuard...
    powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b
)

rem Pe aceasta masina e instalat doar .NET 10, iar app-ul tinta net8:
set "DOTNET_ROLL_FORWARD=Major"
cd /d "%APPDIR%"
start "" "%EXE%"
