@echo off
chcp 65001 >nul
net session >nul 2>&1
if errorlevel 1 (
  echo 请右键点击 uninstall.bat，选择“以管理员身份运行”。
  pause
  exit /b 1
)
schtasks /delete /tn GameGuard /f >nul 2>&1
schtasks /delete /tn GameGuardEnforcer /f >nul 2>&1
taskkill /f /im GameGuard.exe >nul 2>&1
timeout /t 1 >nul
rmdir /s /q "%ProgramFiles%\GameGuard" 2>nul
del "%ProgramData%\Microsoft\Windows\Start Menu\Programs\游戏时间守护 - 家长设置.lnk" 2>nul
set /p KEEP=是否同时删除配置和游戏记录？(Y/N)：
if /i "%KEEP%"=="Y" rmdir /s /q "%ProgramData%\GameGuard"
echo 已卸载。
pause
