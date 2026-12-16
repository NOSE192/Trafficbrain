@echo off
rem Test without MSFS: fetches live traffic around Frankfurt (or LAT LON given as arguments)
rem and runs the interpolation with all checks. Results go to logs\<date>_dry\.
rem   dry-run.bat [LAT LON] [browser / app / none]
cd /d "%~dp0"
title LiveTraffic MSFS - dry run
if exist runtime\node.exe (set "NODE=runtime\node.exe") else (set "NODE=node")
if not exist node_modules\node-simconnect call npm install --omit=dev
set WIN=
if not "%~3"=="" set WIN=--window=%~3
if "%~1"=="" ("%NODE%" src\main.js --dry 50.033 8.57) else ("%NODE%" src\main.js --dry %1 %2 %WIN%)
pause
