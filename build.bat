@echo off
chcp 65001 >nul
cd /d "%~dp0"
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" (
  echo 找不到 .NET Framework 4 编译器 csc.exe，请在“启用或关闭 Windows 功能”里打开 .NET Framework 4.8。
  pause
  exit /b 1
)
echo 正在编译 GameGuard.exe ...
"%CSC%" /nologo /target:winexe /platform:anycpu /optimize+ /codepage:65001 /out:GameGuard.exe /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll GameGuard.cs
if errorlevel 1 (
  echo.
  echo 编译失败，请把上面的错误信息发给我。
  pause
  exit /b 1
)
echo 编译成功：%~dp0GameGuard.exe
exit /b 0
