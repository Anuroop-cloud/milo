@echo off
rem milo.cmd - Terminal Milo. "milo shift", "milo ask "what needs me?"", "milo journal tail", or just "milo" for the live view.
rem It runs Milo.exe (next to this file) in terminal mode: no second pet, tray icon or bridge, and the running Milo keeps going.
rem A batch file waits for Milo.exe to finish (cmd and PowerShell don't when you type a windowed exe at the prompt), so the
rem answer and your prompt come out in the right order and the live view gets the keyboard to itself.
setlocal
set "MILO_CLI_WRAPPER=1"
if "%~1"=="" goto live
"%~dp0Milo.exe" --cli %*
exit /b %errorlevel%
:live
"%~dp0Milo.exe" --tui
exit /b %errorlevel%
