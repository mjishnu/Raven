@echo off
setlocal

set "CERT_FILE=%~dp0raven.cer"

if not exist "%CERT_FILE%" (
    echo Certificate file not found: "%CERT_FILE%"
    pause
    exit /b 1
)

net session >nul 2>&1
if %errorlevel% neq 0 (
    echo Requesting administrator privileges...
    rem Pass the path as data: quoting it into the command breaks on apostrophes.
    set "RAVEN_CERT_HELPER=%~f0"
    powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process -FilePath $env:RAVEN_CERT_HELPER -Verb RunAs"
    exit /b
)

certutil -addstore -f Root "%CERT_FILE%" >nul
if %errorlevel% neq 0 (
    echo Failed to install certificate into Trusted Root Certification Authorities.
    pause
    exit /b 1
)

echo Certificate installed successfully to Trusted Root Certification Authorities (Local Machine).
pause
exit /b 0
