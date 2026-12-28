@echo off
setlocal DisableDelayedExpansion
chcp 65001 >nul
"%~dp0runtime\python.exe" -B -X utf8 "%~dp0assistant\setup.py" install
if errorlevel 1 echo Slugchat - Please extract the complete Windows ZIP and try again.
pause
