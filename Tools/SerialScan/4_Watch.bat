@echo off
cd /d "%~dp0"
call "%~dp0_FindExe.bat" || exit /b 1
echo.
echo  Watch which registers CHANGE. Read-only - nothing is written.
echo.
echo  Use this when a device answers but you do not know what its
echo  registers mean. Start this, then change something on the device
echo  (apply pressure, press RUN on its front panel) and see what moves.
echo.
echo  Close IJPSystem app first - it holds the port.
echo.
set "PORT=COM8"
set "BAUD=115200"
set "UNIT=3"
set "RANGE=0-200"
set /p PORT=Port   [%PORT%]    :
set /p BAUD=Baud   [%BAUD%] :
set /p UNIT=UnitId [%UNIT%]       :
set /p RANGE=Range  [%RANGE%]  :
echo.
"%EXE%" --ports %PORT% --bauds %BAUD% --units %UNIT% --watch %RANGE%
pause
