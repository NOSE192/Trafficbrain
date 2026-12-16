@echo off
rem LiveTraffic MSFS - start after MSFS is running (it will also wait for it).
rem   start.bat           asks which window to open (browser / app / none)
rem   start.bat app       separate app window   (also: browser, none)
cd /d "%~dp0"
title LiveTraffic MSFS
rem The release ships its own Node.js in runtime\; a source checkout uses the installed one.
if exist runtime\node.exe (set "NODE=runtime\node.exe") else (set "NODE=node")
if "%NODE%"=="node" (where node >nul 2>nul || (echo Node.js not found. Install it from https://nodejs.org & pause & exit /b 1))
if not exist node_modules\node-simconnect (
    echo Installing dependencies...
    call npm install --omit=dev || (pause & exit /b 1)
)
if "%~1"=="" ("%NODE%" src\main.js) else ("%NODE%" src\main.js --window=%~1)
pause
