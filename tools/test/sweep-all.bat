@echo off
REM Full sweep: deploy -> launch -> L1 + L2 + L3 -> log oracle -> report.
REM Occupies the desktop for 6-15 minutes. Fire it and walk away.
REM Report lands in TestResults\sweep-<timestamp>\report.md
setlocal
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0run-sweep.ps1" -All -Deploy -Yes
set CODE=%ERRORLEVEL%
echo.
echo ===============================================
if %CODE%==0 echo   [0] ALL PASS
if %CODE%==1 echo   [1] TEST FAILURES
if %CODE%==2 echo   [2] PASSED but log oracle found exception/crash
if %CODE%==3 echo   [3] Preflight/Deploy/Launch failed - tests did not run
echo ===============================================
echo.
exit /b %CODE%
