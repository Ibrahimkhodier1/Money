@echo off
REM Test 1: engine self-tests + API with the mock ZATCA + end-to-end checks. Results go to test1-results.txt.
cd /d "%~dp0"
chcp 65001 >nul
where dotnet >nul 2>nul
if errorlevel 1 (
  echo .NET SDK not found. Install the .NET 8 SDK from https://dotnet.microsoft.com/download and run this again.
  pause
  exit /b 1
)
echo Installed .NET SDKs:
dotnet --list-sdks
echo.
dotnet run -c Release --project tests\ZatcaConnector.E2E
echo.
pause
