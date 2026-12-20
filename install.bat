@echo off
chcp 65001 >nul
cd /d "%~dp0"
net session >nul 2>&1
if errorlevel 1 (
  echo 请右键点击 install.bat，选择“以管理员身份运行”。
  pause
  exit /b 1
)

if not exist GameGuard.exe call build.bat
if not exist GameGuard.exe exit /b 1

set "DEST=%ProgramFiles%\GameGuard"
set "DATA=%ProgramData%\GameGuard"

taskkill /f /im GameGuard.exe >nul 2>&1
if not exist "%DEST%" mkdir "%DEST%"
copy /y GameGuard.exe "%DEST%\GameGuard.exe" >nul
if errorlevel 1 (
  echo 复制文件失败。
  pause
  exit /b 1
)

if not exist "%DATA%\usage" mkdir "%DATA%\usage"
rem 用时记录目录：普通用户可写；配置文件：普通用户只读
icacls "%DATA%\usage" /grant *S-1-5-32-545:(OI)(CI)M >nul

echo.
echo 孩子是不是直接用当前这个账户（%USERNAME%）玩游戏？
choice /c YN /m "Y = 是，这个账户也要限制    N = 否，孩子有自己的账户"
if errorlevel 2 (
  "%DEST%\GameGuard.exe" /init exempt
) else (
  "%DEST%\GameGuard.exe" /init limit
)

powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0register_task.ps1"
if errorlevel 1 (
  echo 创建计划任务失败。
  pause
  exit /b 1
)

rem 在开始菜单放一个“家长设置”快捷方式
powershell -NoProfile -Command "$s=(New-Object -ComObject WScript.Shell).CreateShortcut([Environment]::GetFolderPath('CommonPrograms')+'\游戏时间守护 - 家长设置.lnk');$s.TargetPath='%DEST%\GameGuard.exe';$s.Arguments='/settings';$s.Save()"

echo.
echo 安装完成！现在会打开【家长设置】，请设置好规则后点“保存”。
echo 被限制的账户 1 分钟内右下角会出现一个时钟图标（也可以直接双击 GameGuard.exe）。
echo.
start "" "%DEST%\GameGuard.exe" /settings
pause
