@echo off
setlocal
set "COMPILER=%~1"
if "%COMPILER%"=="" set "COMPILER=AtlusScriptCompiler.exe"
set "SCRIPT_DIR=%~dp0"
set "PAK_DIR=%SCRIPT_DIR%..\TacticsOverhaul\FEmulator\PAK\BATTLE\RESIDENT_COMMON.PAC\script"
set "CPK_DIR=%SCRIPT_DIR%..\TacticsOverhaul\P5REssentials\CPK\TacticsOverhaul\BATTLE\SCRIPT"
if not exist "%PAK_DIR%" mkdir "%PAK_DIR%"
if not exist "%CPK_DIR%" mkdir "%CPK_DIR%"
"%COMPILER%" -In "%SCRIPT_DIR%PLAYERAI.flow" -Out "%PAK_DIR%\PlayerAI.bf" -Compile -OutFormat V3BE -Library P5R -Encoding P5R_EFIGS
if errorlevel 1 exit /b %errorlevel%
copy /Y "%PAK_DIR%\PlayerAI.bf" "%CPK_DIR%\PLAYERAI.BF" >nul
echo Compiled PlayerAI.bf successfully.
