@echo off
rem  Drag log files (yyyy-MM-dd.txt) or a log folder onto this file.
rem  The report is saved next to the log and opens in the browser.
rem  ASCII only - Korean text breaks in the CP949 console.
setlocal
chcp 65001 > nul
if "%~1"=="" (
  echo.
  echo  Drag a log file ^(2026-09-14.txt^) or a log folder onto LogReport.bat
  echo.
  echo  Or:  LogReport.bat C:\Logs --days 7
  echo.
  pause
  exit /b 1
)
dotnet run --project "%~dp0LogReport.csproj" -c Release -- %*
if errorlevel 1 pause
