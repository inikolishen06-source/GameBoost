@echo off
chcp 65001 >nul
rem ===== GameBoost: build and install as a normal Windows program =====
net session >nul 2>&1
if errorlevel 1 (
  powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
  exit /b
)
cd /d "%~dp0"
set "DEST=%ProgramFiles%\GameBoost"
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" (
  echo .NET Framework 4 compiler not found> build_log.txt
  echo .NET Framework 4 compiler not found.
  pause
  exit /b 1
)

echo [1/4] Building GameBoost.exe...
if exist GameBoost.exe del /q GameBoost.exe
"%CSC%" /nologo /codepage:65001 /target:winexe /optimize+ /platform:anycpu /win32manifest:app.manifest /out:GameBoost.exe /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.ServiceProcess.dll /resource:lang.tsv,lang.tsv GameBoost.cs > build_log.txt 2>&1
if not exist GameBoost.exe (
  type build_log.txt
  echo.
  echo BUILD FAILED. See build_log.txt
  pause
  exit /b 1
)
echo BUILD OK>> build_log.txt

echo [2/4] Installing to "%DEST%"...
taskkill /im GameBoost.exe /f >nul 2>&1
if not exist "%DEST%" mkdir "%DEST%"
copy /y GameBoost.exe "%DEST%\GameBoost.exe" >nul

echo [3/4] Shortcuts and "Installed apps" entry...
powershell -NoProfile -Command "$w=New-Object -ComObject WScript.Shell; foreach($d in @([Environment]::GetFolderPath('CommonPrograms'),[Environment]::GetFolderPath('Desktop'))){ $l=$w.CreateShortcut((Join-Path $d 'GameBoost.lnk')); $l.TargetPath=$env:DEST+'\GameBoost.exe'; $l.WorkingDirectory=$env:DEST; $l.Description='GameBoost'; $l.Save() }; $u=$w.CreateShortcut((Join-Path ([Environment]::GetFolderPath('CommonPrograms')) 'Uninstall GameBoost.lnk')); $u.TargetPath=$env:DEST+'\GameBoost.exe'; $u.Arguments='/uninstall'; $u.WorkingDirectory=$env:TEMP; $u.Save()"
set "UK=HKLM\Software\Microsoft\Windows\CurrentVersion\Uninstall\GameBoost"
reg add "%UK%" /v DisplayName /t REG_SZ /d "GameBoost" /f >nul
reg add "%UK%" /v DisplayVersion /t REG_SZ /d "1.0" /f >nul
reg add "%UK%" /v Publisher /t REG_SZ /d "GameBoost" /f >nul
reg add "%UK%" /v DisplayIcon /t REG_SZ /d "%DEST%\GameBoost.exe" /f >nul
reg add "%UK%" /v InstallLocation /t REG_SZ /d "%DEST%" /f >nul
reg add "%UK%" /v UninstallString /t REG_SZ /d "\"%DEST%\GameBoost.exe\" /uninstall" /f >nul
reg add "%UK%" /v QuietUninstallString /t REG_SZ /d "\"%DEST%\GameBoost.exe\" /uninstall /quiet" /f >nul
reg add "%UK%" /v NoModify /t REG_DWORD /d 1 /f >nul
reg add "%UK%" /v NoRepair /t REG_DWORD /d 1 /f >nul
reg add "%UK%" /v EstimatedSize /t REG_DWORD /d 200 /f >nul

echo [4/4] Autostart
choice /c YN /m "Start GameBoost with Windows (in the tray)"
if errorlevel 2 (
  schtasks /delete /tn "GameBoost" /f >nul 2>&1
  echo Autostart off.
) else (
  schtasks /create /tn "GameBoost" /tr "\"%DEST%\GameBoost.exe\" /tray" /sc onlogon /rl highest /f >nul
  echo Autostart on.
)
echo INSTALL OK: %DEST%>> build_log.txt

echo.
echo Done! GameBoost is installed in "%DEST%".
echo Start it from the GameBoost shortcut on the desktop or in the Start menu.
echo Uninstall: Settings - Apps - Installed apps - GameBoost - Uninstall.
echo You can delete this source folder now.
start "" "%DEST%\GameBoost.exe"
pause
