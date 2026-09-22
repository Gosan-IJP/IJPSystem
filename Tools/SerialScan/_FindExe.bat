@echo off
rem Locate SerialScan.exe and return it in %EXE%.
rem
rem Why: the .bat files sit in the SOURCE folder, but the self-contained exe is
rem built into publish\. Copying the source folder to a control PC and running
rem the .bat there fails with "'SerialScan.exe' is not recognized" (2026-09-21).
rem Look next to the .bat first, then in publish\, then in the build output.
rem No setlocal here - %EXE% must survive back to the caller.

set "EXE=%~dp0SerialScan.exe"
if exist "%EXE%" exit /b 0

set "EXE=%~dp0publish\SerialScan.exe"
if exist "%EXE%" exit /b 0

set "EXE=%~dp0bin\Release\net8.0\win-x86\SerialScan.exe"
if exist "%EXE%" exit /b 0

set "EXE=%~dp0bin\Release\net8.0\SerialScan.exe"
if exist "%EXE%" exit /b 0

echo.
echo  SerialScan.exe not found.
echo.
echo  On a control PC: copy the publish\ folder and run the .bat inside it.
echo  On the dev PC:   build it first -
echo    dotnet publish Tools\SerialScan\SerialScan.csproj -c Release -r win-x86 ^
--self-contained true -p:PublishSingleFile=true -o Tools\SerialScan\publish
echo.
set "EXE="
pause
exit /b 1
