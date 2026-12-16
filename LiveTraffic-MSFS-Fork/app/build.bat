@echo off
rem Builds ..\LiveTraffic MSFS.exe (launcher that can be pinned to the taskbar + the program window).
rem Only needed after changing LiveTraffic.cs - the built exe and the DLLs are shipped.
rem Uses the C# compiler of .NET Framework 4 (part of Windows) and the WebView2 SDK from nuget.org.
setlocal
cd /d "%~dp0"
set WV2VER=1.0.4258.31
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" (echo .NET Framework 4 compiler not found: %CSC% & pause & exit /b 1)

if not exist Microsoft.Web.WebView2.Core.dll (
    echo Downloading WebView2 SDK %WV2VER% from nuget.org...
    if not exist sdk mkdir sdk
    "%WINDIR%\System32\curl.exe" -sSL -o sdk\webview2.zip https://www.nuget.org/api/v2/package/Microsoft.Web.WebView2/%WV2VER% || (pause & exit /b 1)
    "%WINDIR%\System32\tar.exe" -xf sdk\webview2.zip -C sdk lib/net462 runtimes/win-x64/native || (pause & exit /b 1)
    copy /y sdk\lib\net462\Microsoft.Web.WebView2.Core.dll . >nul
    copy /y sdk\lib\net462\Microsoft.Web.WebView2.WinForms.dll . >nul
    copy /y sdk\runtimes\win-x64\native\WebView2Loader.dll . >nul
    rmdir /s /q sdk
)

rem Console exe: the launcher runs in its console; the window (--window) detaches from it.
"%CSC%" /nologo /target:exe /platform:x64 /optimize+ "/out:..\LiveTraffic MSFS.exe" /win32icon:icon.ico ^
    /r:Microsoft.Web.WebView2.Core.dll /r:Microsoft.Web.WebView2.WinForms.dll ^
    /r:System.Windows.Forms.dll /r:System.Drawing.dll ^
    LiveTraffic.cs || (pause & exit /b 1)
echo Built LiveTraffic MSFS.exe
