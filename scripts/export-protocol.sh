#!/usr/bin/env bash
# 重新导出 RoomKit 通用协议（服务端 + .NET 客户端）。
# 用法：PROTOCOL_EXPORT_TOOL=/path/to/ProtocolExportTool ./scripts/export-protocol.sh
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
PROTO="$ROOT/proto"
SERVER_OUT="$ROOT/src/RoomKit.Fantasy/Protocol/Server"
CLIENT_OUT="$ROOT/src/RoomKit.Fantasy.Client/Protocol/Client"
TOOL="${PROTOCOL_EXPORT_TOOL:-$ROOT/../RollsRoyceServer/Tools/ProtocolExportTool}"

if [ -x "${LOCALAPPDATA:-}/Microsoft/dotnet/dotnet.exe" ]; then
  DOTNET="${LOCALAPPDATA}/Microsoft/dotnet/dotnet.exe"
else
  DOTNET="${DOTNET:-dotnet}"
fi

cd "$TOOL"
"$DOTNET" ProtocolExport.dll -p "$PROTO" -o "s:cs=$SERVER_OUT"
"$DOTNET" ProtocolExport.dll -p "$PROTO" -o "c:cs=$CLIENT_OUT"
echo "导出完成：$SERVER_OUT / $CLIENT_OUT"
