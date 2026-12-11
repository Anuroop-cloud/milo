@echo off
rem Connects Milo to Claude Code, runs one short READ-ONLY task so you can watch Milo react, then leaves you in Claude Code.
setlocal
cd /d "%~dp0"
title Milo x Claude Code
set "MILO=%LOCALAPPDATA%\Programs\Milo\Milo.exe"
if not exist "%MILO%" goto :nomilo

"%MILO%" --connect-claude
type "%APPDATA%\Milo\last-command.txt"
echo.

set "CLAUDE="
for /f "delims=" %%P in ('where claude 2^>nul') do if not defined CLAUDE set "CLAUDE=%%P"
if not defined CLAUDE if exist "%USERPROFILE%\.local\bin\claude.exe" set "CLAUDE=%USERPROFILE%\.local\bin\claude.exe"
if not defined CLAUDE if exist "%APPDATA%\npm\claude.cmd" set "CLAUDE=%APPDATA%\npm\claude.cmd"
rem The Claude desktop app bundles the Claude Code CLI here (newest version folder wins) without putting it on PATH.
if not defined CLAUDE for /f "delims=" %%P in ('dir /b /s /o:-d "%APPDATA%\Claude\claude-code\claude.exe" 2^>nul') do if not defined CLAUDE set "CLAUDE=%%P"
if not defined CLAUDE goto :noclaude
echo Using %CLAUDE%
echo.
echo Short read-only test on Haiku. Watch Milo in this window's corner: thinking, working, done.
echo.
call "%CLAUDE%" -p "Using only the Glob and Read tools (no edits, no shell commands), look at the src folder here and describe what Milo.exe does in 3 short bullet points, under 80 words total." --model haiku --allowedTools "Glob,Read"
echo exit=%errorlevel% > "%~dp0try-claude.log"
echo.
echo ---- Test finished. Starting Claude Code here; type /exit to leave. ----
call "%CLAUDE%"
exit /b 0

:nomilo
echo Milo is not installed yet. Run install.cmd first.
pause
exit /b 1

:noclaude
echo Claude Code was not found on this PC. Install it from https://code.claude.com and run this again.
echo noclaude > "%~dp0try-claude.log"
pause
exit /b 1
