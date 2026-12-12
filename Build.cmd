@echo off
rem Local IL build into bin\. Usage: Build.cmd [Debug|Release] (default: Debug)
rem For official Native AOT release builds, use Publish.cmd.
setlocal
cd /d "%~dp0"
set "CONFIG=%~1"
if "%CONFIG%"=="" set "CONFIG=Debug"

set "APP_EXE=%~dp0bin\JeekRemoteManager.exe"
powershell.exe -NoProfile -Command "$target=[IO.Path]::GetFullPath($env:APP_EXE); $ids=@(); foreach($process in (Get-CimInstance Win32_Process -Filter 'Name=''JeekRemoteManager.exe''')) { if($process.ExecutablePath -and [IO.Path]::GetFullPath($process.ExecutablePath) -eq $target) { $ids += $process.ProcessId; Stop-Process -Id $process.ProcessId -Force -ErrorAction SilentlyContinue } }; if($ids.Count -gt 0) { Wait-Process -Id $ids -Timeout 10 -ErrorAction SilentlyContinue }"

del /q "bin\*.deps.json" "bin\*.runtimeconfig.json" "bin\*.dll" "bin\*.pdb" 2>nul
rd /s /q "bin\Libs" 2>nul

echo Building IL (%CONFIG%)...
dotnet build "%~dp0JeekRemoteManager\JeekRemoteManager.csproj" -c %CONFIG% -p:PublishAot=false
if errorlevel 1 (
    echo.
    echo Build FAILED.
    echo %cmdcmdline% | find /i "/c" >nul && pause
    exit /b 1
)

echo.
echo Build succeeded (%CONFIG% IL) -^> "%~dp0bin"
endlocal
