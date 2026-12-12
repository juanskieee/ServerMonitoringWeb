@echo off
setlocal
cd /d "%~dp0"
if not exist "ServerMonitoringAgent.exe" (
  echo Missing published executable.
  exit /b 1
)
if not exist "agentsettings.json" (
  echo Create the private agentsettings.json first.
  exit /b 1
)
sc.exe query ServerMonitoringAgent >nul 2>&1
if not errorlevel 1 (
  echo Service already exists. Do not overwrite it; follow the approved upgrade procedure.
  exit /b 1
)
echo Install only from an administrator-protected local directory, with private configuration ACLs.
choice /C YN /M "Confirm approved installation and permissions"
if errorlevel 2 exit /b 1
sc.exe create ServerMonitoringAgent binPath= "\"%~dp0ServerMonitoringAgent.exe\"" start= auto obj= "NT AUTHORITY\LocalService" DisplayName= "Server Monitoring Agent"
if errorlevel 1 exit /b 1
sc.exe start ServerMonitoringAgent
if errorlevel 1 (
  echo Start failed. Inspect the Application event log privately; use Uninstall.bat if needed.
  exit /b 1
)
sc.exe query ServerMonitoringAgent
echo Verify RUNNING status and fresh dashboard metrics before ending the approved test.
