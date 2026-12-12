@echo off
rem Builds Milo from src\ with the C# compiler that ships inside Windows (.NET Framework 4.x) and installs him to
rem %LOCALAPPDATA%\Programs\Milo (outside OneDrive, so sync can never lock or offload the running exe). Then starts him.
setlocal
cd /d "%~dp0"
set "DEST=%LOCALAPPDATA%\Programs\Milo"
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" (echo Could not find csc.exe from .NET Framework 4.> build.log & type build.log & pause & exit /b 1)

rem System.Speech (the free Windows voice) lives in the WPF folder next to csc.exe, which csc doesn't search by default.
for %%D in ("%CSC%") do set "WPF=%%~dpDWPF"

rem Stop a running Milo and give Windows a moment to release the exe before overwriting it.
taskkill /im Milo.exe /f >nul 2>&1
ping -n 2 127.0.0.1 >nul
if not exist "%DEST%" mkdir "%DEST%"

"%CSC%" /nologo /target:winexe /optimize+ /out:"%DEST%\Milo.exe" /win32icon:src\milo.ico ^
  /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll /r:System.Security.dll /r:System.Numerics.dll /lib:"%WPF%" /r:System.Speech.dll src\*.cs > build.log 2>&1
if errorlevel 1 (type build.log & echo. & echo Build failed - details in build.log & pause & exit /b 1)
copy /y src\Milo.exe.config "%DEST%\Milo.exe.config" >nul
copy /y defaults.json "%DEST%\defaults.json" >nul
rem Terminal Milo: "milo shift" etc. (Milo.exe --cli). Add %DEST% to your PATH to type it from any folder (see README).
copy /y milo.cmd "%DEST%\milo.cmd" >nul
rem Sample packs (PACKS.md): copied once, never over a pack you already have; they stay disabled until /packs enable.
for /d %%P in (packs\samples\*) do if not exist "%APPDATA%\Milo\packs\%%~nxP" xcopy /e /i /q "%%P" "%APPDATA%\Milo\packs\%%~nxP\" >nul
if exist "%DEST%\memory-env\Scripts\python.exe" copy /y memory\milo_memory.py "%DEST%\milo_memory.py" >nul
echo Installed to %DEST%>> build.log
start "" "%DEST%\Milo.exe"
