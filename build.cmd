@echo off
rem Build widget with the .NET Framework built-in compiler (no installs needed)
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" set CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe
"%CSC%" /nologo /target:winexe /optimize+ /codepage:65001 /out:"%~dp0ClockWidget.exe" "%~dp0ClockWidget.cs" /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll
if errorlevel 1 (echo BUILD FAILED & exit /b 1)
echo OK
