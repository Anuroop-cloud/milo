@echo off
rem Builds tests\*.cs together with src\*.cs into %TEMP%\MiloTests.exe and runs it. Exit code = number of failed tests.
rem Doesn't touch the installed Milo (unlike install.cmd), so it's safe while Milo is running.
setlocal
cd /d "%~dp0"
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" (echo Could not find csc.exe from .NET Framework 4. & exit /b 1)
for %%D in ("%CSC%") do set "WPF=%%~dpDWPF"
set "OUT=%TEMP%\MiloTests.exe"

"%CSC%" /nologo /target:exe /main:Milo.Tests.Runner /out:"%OUT%" ^
  /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll /r:System.Security.dll /r:System.Numerics.dll /lib:"%WPF%" /r:System.Speech.dll src\*.cs tests\*.cs
if errorlevel 1 (echo. & echo Test build failed. & exit /b 1)
"%OUT%"
exit /b %errorlevel%
