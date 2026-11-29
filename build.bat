@echo off
title Building Treasure Hunters Companion
cd /d "%~dp0"
where dotnet >nul 2>nul
if errorlevel 1 (
  echo The .NET 10 SDK is not installed.
  echo Download it here: https://dotnet.microsoft.com/download/dotnet/10.0  ^(".NET SDK", Windows x64^)
  echo Then run build.bat again.
  pause
  exit /b 1
)
rem close the Companion if it's running, so its file can be replaced
taskkill /im TreasureHuntersCompanion.exe /f >nul 2>nul
timeout /t 1 /nobreak >nul
if exist dist rmdir /s /q dist
echo Building Treasure Hunters Companion (1-2 minutes the first time)...
dotnet publish tools\Companion\Companion.csproj -c Release -r win-x64 --self-contained true ^
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true ^
  -p:EnableCompressionInSingleFile=true -p:DebugType=none -o dist
if errorlevel 1 (
  echo.
  echo The build failed. Copy the error above and send it to Claude.
  pause
  exit /b 1
)
rem only the app itself is needed
for %%F in (dist\*) do if /i not "%%~nxF"=="TreasureHuntersCompanion.exe" del "%%F"
rem desktop shortcut
powershell -NoProfile -Command "$s=(New-Object -ComObject WScript.Shell).CreateShortcut([Environment]::GetFolderPath('Desktop')+'\Treasure Hunters Companion.lnk'); $s.TargetPath='%~dp0dist\TreasureHuntersCompanion.exe'; $s.WorkingDirectory='%~dp0dist'; $s.Save()" >nul 2>nul
echo.
echo Done! TreasureHuntersCompanion.exe is in the dist folder, and there's a shortcut on your desktop.
echo You can copy the exe anywhere you like. Starting it now...
start "" "dist\TreasureHuntersCompanion.exe"
timeout /t 4 >nul
