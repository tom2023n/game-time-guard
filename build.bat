@echo off
chcp 65001 >nul
cd /d "%~dp0"
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" (
  echo 找不到 .NET Framework 4 编译器 csc.exe。
  pause
  exit /b 1
)
echo 正在生成 GameGuard.exe ...
"%CSC%" /nologo /target:winexe /platform:anycpu /optimize+ /codepage:65001 /win32icon:GameGuard.ico /out:GameGuard.exe /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll GameGuard.cs
if errorlevel 1 (
  echo.
  echo 生成失败，请把上面的错误信息截图发给我。
  pause
  exit /b 1
)
echo.
echo 完成！同一个文件夹里的 GameGuard.exe 就是安装程序。
echo 把它发给家长，双击就能安装，不需要其他文件。
echo.
pause
