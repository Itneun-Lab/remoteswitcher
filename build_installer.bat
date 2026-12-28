@echo off
rem Builds the per-user MSI. Thin wrapper around installer\build-msi.ps1.
rem   build_installer.bat                version from Directory.Build.props
rem   build_installer.bat 1.4.1          given version
rem   build_installer.bat -SkipPublish   options are passed through
setlocal
set "FIRST=%~1"
if not defined FIRST goto passthrough
if "%FIRST:~0,1%"=="-" goto passthrough
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0installer\build-msi.ps1" -Version %*
exit /b %errorlevel%

:passthrough
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0installer\build-msi.ps1" %*
exit /b %errorlevel%
