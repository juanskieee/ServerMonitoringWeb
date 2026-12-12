@echo off
setlocal
echo This removes only the ServerMonitoringAgent service. Configuration and files are preserved.
choice /C YN /M "Confirm approved service removal"
if errorlevel 2 exit /b 1
sc.exe stop ServerMonitoringAgent
rem Delete marks a running service for deletion after it stops.
sc.exe delete ServerMonitoringAgent
if errorlevel 1 exit /b 1
echo Verify the service has stopped and is removed before changing files.
