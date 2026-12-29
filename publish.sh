#!/usr/bin/env bash
# 从仓库根目录运行。每次生成独立目录，保留已有构建。
set -euo pipefail
cd -- "$(dirname -- "$0")"
RID="${1:-win-x64}"
case "$RID" in win-x64|linux-x64|linux-arm64|osx-x64|osx-arm64|win-arm64) ;; *) echo "Unknown RID: $RID" >&2; exit 2 ;; esac
export PATH="$HOME/.dotnet:$PATH"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_gcServer=0 MSBUILDDISABLENODEREUSE=1
mkdir -p dist
OUT=$(mktemp -d "dist/$RID.XXXXXXXX")
dotnet publish src/Oarloom.App/Oarloom.App.csproj -c Release -r "$RID" -o "$OUT" \
    --self-contained true -m:1 -nodeReuse:false -p:UseSharedCompilation=false \
    -p:Crossgen2ExtraCommandLineArgs=--parallelism:1 -p:DebugType=none
test -f "$OUT/Oarloom.exe" || test -f "$OUT/Oarloom"
test ! -e "$OUT/Kdbndp.dll"
cp LICENSE THIRD-PARTY-NOTICES.md README.md "$OUT/"
echo "Build: $OUT"
