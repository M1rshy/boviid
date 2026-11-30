@echo off
setlocal
set "BOVIID=%~dp0publish\BoviID.exe"
if not exist "%BOVIID%" (
    echo See README.md to build BoviID for Windows.
    pause
    exit /b 1
)
start "" "%BOVIID%" %*
exit /b %errorlevel%
