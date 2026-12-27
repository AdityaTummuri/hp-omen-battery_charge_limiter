@echo off
setlocal
title Build HP Battery Limiter

set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"

if not exist "%CSC%" (
    echo [ERROR] Could not find .NET Framework 4.x csc.exe.
    echo Enable ".NET Framework 4.8" in Windows Features and try again.
    pause
    exit /b 1
)

echo Using compiler: %CSC%
"%CSC%" /nologo /target:winexe /optimize+ /platform:anycpu ^
    /r:System.dll ^
    /r:System.Core.dll ^
    /r:System.Drawing.dll ^
    /r:System.Windows.Forms.dll ^
    /r:System.Management.dll ^
    /out:"%~dp0HpBatteryLimiter.exe" ^
    "%~dp0HpBatteryLimiter.cs"

if errorlevel 1 (
    echo.
    echo [ERROR] Build failed.
    pause
    exit /b 1
)

echo.
echo [OK] Built %~dp0HpBatteryLimiter.exe
echo Running built-in hysteresis self-test...
"%~dp0HpBatteryLimiter.exe" --selftest
echo.
echo Done! Double-click HpBatteryLimiter.exe (accept the UAC prompt) to launch the tray app.
pause
