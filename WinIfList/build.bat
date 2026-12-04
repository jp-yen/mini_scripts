@echo off
setlocal
cd /d "%~dp0"

set "CSC_EXE=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC_EXE%" (
    set "CSC_EXE=C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe"
)

if not exist "%CSC_EXE%" (
    echo [ERROR] csc.exe not found under Microsoft.NET v4.0.30319.
    exit /b 1
)

echo Building WinIfList.exe with: %CSC_EXE%
"%CSC_EXE%" /nologo /target:winexe /optimize+ /codepage:65001 /utf8output /out:WinIfList.exe /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Management.dll src\*.cs

if errorlevel 1 (
    echo [ERROR] Build failed with exit code %ERRORLEVEL%.
    exit /b %ERRORLEVEL%
)

echo [OK] Build succeeded: %~dp0WinIfList.exe
exit /b 0
