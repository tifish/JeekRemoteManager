@echo off
rem Official Native AOT release publish into publish\. Usage: Publish.cmd [version]
rem Always compiles Native AOT (Release, win-x64). For local IL debugging, use Build.cmd or Run.cmd.
setlocal
cd /d "%~dp0"

set "VERSION=%~1"
if "%VERSION%"=="" (
    for /f "usebackq delims=" %%v in (`git rev-list --count HEAD 2^>nul`) do set "VERSION=%%v"
)
if "%VERSION%"=="" set "VERSION=0"

set "OUT_DIR=%~dp0publish"
if exist "%OUT_DIR%" rd /s /q "%OUT_DIR%"

echo Publishing Native AOT Release (v%VERSION%)...
dotnet publish "%~dp0JeekRemoteManager\JeekRemoteManager.csproj" -c Release -r win-x64 -p:PublishAot=true -p:Version=%VERSION%.0.0 -o "%OUT_DIR%"
if errorlevel 1 (
    echo.
    echo Publish FAILED.
    echo %cmdcmdline% | find /i "/c" >nul && pause
    exit /b 1
)

if not exist "%OUT_DIR%\JeekRemoteManagerMcp.exe" (
    echo.
    echo Publish FAILED: missing JeekRemoteManagerMcp.exe.
    echo %cmdcmdline% | find /i "/c" >nul && pause
    exit /b 1
)

xcopy /e /i /y "%~dp0bin\Data" "%OUT_DIR%\Data" >nul
if errorlevel 1 (
    echo.
    echo Publish FAILED: could not copy bin\Data.
    echo %cmdcmdline% | find /i "/c" >nul && pause
    exit /b 1
)

del /q /s "%OUT_DIR%\*.pdb" "%OUT_DIR%\*.lib" 2>nul

echo.
echo Publish succeeded (Native AOT v%VERSION%) -^> "%OUT_DIR%"
endlocal
