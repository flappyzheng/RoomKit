@echo off
chcp 65001 >nul
setlocal

REM 重新导出 RoomKit 通用协议（服务端 + .NET 客户端）。
REM 用法：先把 Fantasy-Next 官方 ProtocolExport 工具目录（含 ProtocolExport.dll）的路径设到环境变量 PROTOCOL_EXPORT_TOOL，
REM 或把它放到仓库同级目录 ..\RollsRoyceServer\Tools\ProtocolExportTool（本地开发默认）。

set "ROOT=%~dp0.."
set "PROTO=%ROOT%\proto"
set "SERVER_OUT=%ROOT%\src\RoomKit.Fantasy\Protocol\Server"
set "CLIENT_OUT=%ROOT%\src\RoomKit.Fantasy.Client\Protocol\Client"

set "TOOL=%PROTOCOL_EXPORT_TOOL%"
if "%TOOL%"=="" set "TOOL=%ROOT%\..\RollsRoyceServer\Tools\ProtocolExportTool"

set "DOTNET=dotnet"
if exist "%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe" set "DOTNET=%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe"

pushd "%TOOL%"
"%DOTNET%" ProtocolExport.dll -p "%PROTO%" -o s:cs="%SERVER_OUT%"
set "CODE=%ERRORLEVEL%"
if "%CODE%"=="0" (
  "%DOTNET%" ProtocolExport.dll -p "%PROTO%" -o c:cs="%CLIENT_OUT%"
  set "CODE=%ERRORLEVEL%"
)
popd

echo 导出结束，退出码 %CODE%。
exit /b %CODE%
