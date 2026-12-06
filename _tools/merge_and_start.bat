@echo off
setlocal enabledelayedexpansion

REM ============================================================================
REM Shadowbus / ShadowVs: Merge split text chunks (chs / cht) and launch game
REM
REM Usage:
REM   Double-click from repo root or _tools\, OR pass custom directories:
REM   merge_and_start.bat [ChunksDir] [OutputDir] [PathToShadowverseExe]
REM ============================================================================

set "SCRIPT_DIR=%~dp0"
for %%I in ("%SCRIPT_DIR%..") do set "REPO_ROOT=%%~fI"

set "CHUNKS_DIR=%~1"
set "OUTPUT_DIR=%~2"
set "GAME_EXE=%~3"

if "%CHUNKS_DIR%"=="" set "CHUNKS_DIR=%REPO_ROOT%\Resources\text"
if "%OUTPUT_DIR%"=="" set "OUTPUT_DIR=%CHUNKS_DIR%"

if "%GAME_EXE%"=="" (
    if exist "%REPO_ROOT%\Shadowverse.exe" (
        set "GAME_EXE=%REPO_ROOT%\Shadowverse.exe"
    ) else if exist "%REPO_ROOT%\..\Shadowverse\Shadowverse.exe" (
        set "GAME_EXE=%REPO_ROOT%\..\Shadowverse\Shadowverse.exe"
    )
)

echo [Shadowbus] Merging split localization chunks...
echo   ChunksDir: %CHUNKS_DIR%
echo   OutputDir: %OUTPUT_DIR%

where python >nul 2>nul
if %ERRORLEVEL% EQU 0 (
    python "%SCRIPT_DIR%merge_text_json.py" --chunks-dir "%CHUNKS_DIR%" --output-dir "%OUTPUT_DIR%"
    if %ERRORLEVEL% NEQ 0 (
        echo [ERROR] Python merge failed with exit code %ERRORLEVEL%.
        pause
        exit /b %ERRORLEVEL%
    )
) else (
    echo [Info] Python not found in PATH; using built-in PowerShell merger...
    powershell -NoProfile -ExecutionPolicy Bypass -File "%SCRIPT_DIR%merge_text_json.ps1" -ChunksDir "%CHUNKS_DIR%" -OutputDir "%OUTPUT_DIR%"
    if %ERRORLEVEL% NEQ 0 (
        echo [ERROR] PowerShell merge failed with exit code %ERRORLEVEL%.
        pause
        exit /b %ERRORLEVEL%
    )
)

if not "%GAME_EXE%"=="" if exist "%GAME_EXE%" (
    echo [Shadowbus] Launching %GAME_EXE% ...
    start "" "%GAME_EXE%"
) else (
    echo [Shadowbus] Merge complete! Pass Shadowverse.exe path as 3rd argument or start the game normally.
    pause
)

endlocal
