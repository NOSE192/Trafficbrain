@echo off
chcp 65001 >nul
cd /d %~dp0
echo Cerrando TrafficBrain si estaba abierto...
taskkill /IM TrafficBrain.Core.exe /F >nul 2>&1
echo Bajando cambios de GitHub...
git pull
echo Compilando...
dotnet build TrafficBrain.sln -c Debug
if errorlevel 1 (
  echo.
  echo ERROR de compilacion. Copia el error y pasaselo a Muse.
  pause
  exit /b 1
)
echo Arrancando TrafficBrain...
start "" "src\TrafficBrain.Core\bin\Debug\net8.0-windows\TrafficBrain.Core.exe"
