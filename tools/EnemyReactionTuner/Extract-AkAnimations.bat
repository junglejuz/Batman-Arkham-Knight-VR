@echo off
rem Double-click to extract the real enemy animations from your Arkham Knight install (needs UModel + Python).
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Extract-AkAnimations.ps1" %*
pause
