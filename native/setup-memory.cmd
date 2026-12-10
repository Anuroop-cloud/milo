@echo off
rem Sets up Milo's long-term memory (mem0) on this PC. Run once; safe to run again.
rem   1. finds Python 3.10+         2. makes a private Python environment in %LOCALAPPDATA%\Programs\Milo\memory-env
rem   3. installs pinned packages   4. makes sure Ollama has the free local embedding model (nomic-embed-text, ~270 MB)
rem   5. self-test (no Claude call, no cost)
setlocal EnableDelayedExpansion
cd /d "%~dp0"
set "DEST=%LOCALAPPDATA%\Programs\Milo"
set "ENV=%DEST%\memory-env"
set "LOG=%~dp0setup-memory.log"
echo Milo memory setup %date% %time%> "%LOG%"

rem ---- 1. Python 3.10+
set "PY="
for %%C in ("py -3" "python" "%USERPROFILE%\anaconda3\python.exe" "%LOCALAPPDATA%\Programs\Python\Python312\python.exe" "%LOCALAPPDATA%\Programs\Python\Python311\python.exe") do (
  if not defined PY (
    %%~C -c "import sys; sys.exit(0 if sys.version_info >= (3,10) else 1)" >nul 2>&1 && set "PY=%%~C"
  )
)
if not defined PY (echo Could not find Python 3.10 or newer. Install it from python.org, then run this again.>> "%LOG%" & goto :fail)
echo Using Python: !PY!>> "%LOG%"

rem ---- 2. private environment (keeps Milo's packages away from your other projects)
if not exist "%DEST%" mkdir "%DEST%"
if not exist "%ENV%\Scripts\python.exe" (
  echo Creating environment...>> "%LOG%"
  !PY! -m venv "%ENV%" >> "%LOG%" 2>&1 || goto :fail
)

rem ---- 3. packages (exact versions Milo was tested with)
echo Installing packages (a few minutes the first time)...
"%ENV%\Scripts\python.exe" -m pip install --disable-pip-version-check -q -r memory\requirements.txt >> "%LOG%" 2>&1 || goto :fail
copy /y memory\milo_memory.py "%DEST%\milo_memory.py" >nul

rem ---- 4. Ollama + embedding model
set "OLLAMA=ollama"
where ollama >nul 2>&1 || if exist "%LOCALAPPDATA%\Programs\Ollama\ollama.exe" set "OLLAMA=%LOCALAPPDATA%\Programs\Ollama\ollama.exe"
"%OLLAMA%" --version >nul 2>&1 || (echo Ollama is not installed. Get it from ollama.com, then run this again.>> "%LOG%" & goto :fail)
"%OLLAMA%" list >nul 2>&1 || (start "" /min "%OLLAMA%" serve & ping -n 6 127.0.0.1 >nul)
echo Fetching the embedding model (nomic-embed-text)...
"%OLLAMA%" pull nomic-embed-text >> "%LOG%" 2>&1 || goto :fail

rem ---- 5. self-test
"%ENV%\Scripts\python.exe" "%DEST%\milo_memory.py" --selftest >> "%LOG%" 2>&1 || goto :fail
echo SUCCESS>> "%LOG%"
echo.
echo Milo's memory is ready. Restart Milo (right-click him, Quit, then run install.cmd) to switch it on.
pause
exit /b 0

:fail
echo FAILED>> "%LOG%"
echo.
type "%LOG%"
echo.
echo Setup did not finish. The details are above and in setup-memory.log.
pause
exit /b 1
