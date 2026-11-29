@echo off
setlocal
chcp 65001 >nul
cd /d "%~dp0"
rem Builds the GitHub Release package: release\RustCompanion-<version>-win-x64.zip and release\RustCompanion-<version>-win-x64.zip.sha256
rem Upload BOTH files to a GitHub Release with the tag v<version> (see docs\RELEASES.md). Updater.exe downloads only from Releases.
where dotnet >nul 2>&1 || (echo [ERROR] .NET SDK not found. & goto :fail)
for /f "usebackq delims=" %%v in (`powershell -NoProfile -Command "([xml](Get-Content 'src\RustCompanion.App\RustCompanion.App.csproj')).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1"`) do set VER=%%v
if "%VER%"=="" (echo [ERROR] Cannot read ^<Version^> from RustCompanion.App.csproj. & goto :fail)
echo Version: %VER%
if exist release rmdir /s /q release
mkdir release\pkg
dotnet publish src\RustCompanion.App\RustCompanion.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o release\pkg || (echo [ERROR] App publish failed. & goto :fail)
dotnet publish src\RustCompanion.Updater\RustCompanion.Updater.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -o release\pkg || (echo [ERROR] Updater publish failed. & goto :fail)
copy /y src\RustCompanion.App\Resources\app.ico release\pkg\app.ico >nul
del /q release\pkg\*.pdb 2>nul
set "ZIP=release\RustCompanion-%VER%-win-x64.zip"
powershell -NoProfile -Command "Compress-Archive -Path 'release\pkg\*' -DestinationPath '%ZIP%' -Force" || (echo [ERROR] Zip failed. & goto :fail)
powershell -NoProfile -Command "$h=(Get-FileHash '%ZIP%' -Algorithm SHA256).Hash.ToLower(); Set-Content -Path '%ZIP%.sha256' -Value ($h + '  ' + (Split-Path '%ZIP%' -Leaf)) -Encoding ascii"
echo.
echo Done:
echo   %ZIP%
echo   %ZIP%.sha256
echo Create a GitHub Release with tag v%VER% and attach both files.
pause
exit /b 0

:fail
echo Release build stopped.
pause
exit /b 1
