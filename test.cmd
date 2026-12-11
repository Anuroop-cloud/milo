@echo off
rem The one test command: builds and runs the C# app's tests (native\test.cmd). Exit code = number of failed tests.
call "%~dp0native\test.cmd"
exit /b %errorlevel%
