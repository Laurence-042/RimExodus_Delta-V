@echo off
setlocal DisableDelayedExpansion
where.exe py.exe >nul 2>&1
if errorlevel 1 goto use_python
py.exe -3 -X utf8 "%~dp0export_codex_thread.py" %*
exit /b %errorlevel%

:use_python
python.exe -X utf8 "%~dp0export_codex_thread.py" %*
exit /b %errorlevel%
