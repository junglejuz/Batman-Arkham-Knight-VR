@echo off
rem Double-click to open the AKVR Enemy Reaction Tuner (offline; the game can be closed or running).
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Start-EnemyReactionTuner.ps1" %*
if errorlevel 1 pause
