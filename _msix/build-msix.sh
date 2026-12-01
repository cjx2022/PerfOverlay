#!/usr/bin/env bash
# 构建 PerfOverlay v1.1.0 的 MSIX 包（本地产物，不签名、不提交）
#
# 用法： bash _msix/build-msix.sh
# 前提： D:\winsdk 完整安装（makeappx.exe 在 bin\10.0.28000.0\x64）
#
# 产物： _msix/out/PerfOverlay-1.1.0.msix
# 说明： 商店提交不需要 CA 签名（微软认证后会用自己的证书重签）；
#        本地若要双击安装，需另行自签名并把证书导入「受信任的人」。

set -euo pipefail

# 关键：Git Bash 会把 makeappx 的 /d /p 参数当成路径转译成 D:/，
# 导致 "Unknown command line option: D:/"。本会话实测 MSYS_NO_PATHCONV 默认未设置，
# 必须在这里显式关掉（两个变量都要，少一个仍失败）。
export MSYS2_ARG_CONV_EXCL='*'
export MSYS_NO_PATHCONV=1

# makeappx 参数一律用 Windows 反斜杠绝对路径
winpath() { printf '%s' "$(cygpath -w "$1" 2>/dev/null || echo "$1")"; }

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(dirname "$HERE")"
STAGE="$HERE/stage"
OUT="$HERE/out"
MAKEAPPX="/d/winsdk/bin/10.0.28000.0/x64/makeappx.exe"
EXE="$ROOT/dist/PerfOverlay-1.1.0.exe"
PKG="$OUT/PerfOverlay-1.1.0.msix"

# 候选清单逐级回落（铁律 2）：单一写法必有一半场景失效且静默
if [ ! -x "$MAKEAPPX" ]; then
  for c in \
    "/d/winsdk/App Certification Kit/makeappx.exe" \
    "/c/Program Files (x86)/Windows Kits/10/bin/10.0.28000.0/x64/makeappx.exe" \
    "/c/Program Files/Windows Kits/10/bin/10.0.28000.0/x64/makeappx.exe"; do
    [ -x "$c" ] && MAKEAPPX="$c" && break
  done
fi
[ -x "$MAKEAPPX" ] || { echo "[FAIL] 找不到 makeappx.exe" >&2; exit 1; }
[ -f "$EXE" ] || { echo "[FAIL] 找不到 $EXE，先构建 v1.1.0" >&2; exit 1; }

echo "[1/3] 准备 staging 目录"
rm -rf "$STAGE"
mkdir -p "$STAGE/Assets"
cp "$EXE" "$STAGE/PerfOverlay.exe"
cp "$HERE/AppxManifest.xml" "$STAGE/AppxManifest.xml"
cp "$HERE/Assets/"*.png "$STAGE/Assets/"
# makeappx 对 BOM 敏感：确保 manifest 是 UTF-8 无 BOM
if [ "$(od -An -tx1 -N3 "$STAGE/AppxManifest.xml" | tr -d ' \n')" = "efbbbf" ]; then
  tail -c +4 "$STAGE/AppxManifest.xml" > "$STAGE/.manifest.tmp"
  mv "$STAGE/.manifest.tmp" "$STAGE/AppxManifest.xml"
  echo "      已去掉 manifest 的 UTF-8 BOM"
fi
echo "      exe: $(stat -c%s "$STAGE/PerfOverlay.exe") B"
echo "      manifest: $(stat -c%s "$STAGE/AppxManifest.xml") B"
echo "      assets: $(ls "$STAGE/Assets" | wc -l) 个"

echo "[2/3] 生成 MSIX"
mkdir -p "$OUT"
rm -f "$PKG"
STAGE_W=$(winpath "$STAGE")
PKG_W=$(winpath "$PKG")
"$MAKEAPPX" pack /d "$STAGE_W" /p "$PKG_W" /o 2>&1 | /usr/bin/tail -5

echo "[3/3] 回读验证（unpack 后逐文件比对 sha256）"
VERIFY="$HERE/verify"
rm -rf "$VERIFY"
mkdir -p "$VERIFY"
VERIFY_W=$(winpath "$VERIFY")
"$MAKEAPPX" unpack /p "$PKG_W" /d "$VERIFY_W" 2>&1 | /usr/bin/tail -2
fail=0
for f in PerfOverlay.exe AppxManifest.xml Assets/StoreLogo.png Assets/Square44x44Logo.png Assets/Square150x150Logo.png Assets/Wide310x150Logo.png; do
  a=$(sha256sum "$STAGE/$f" | cut -d' ' -f1)
  b=$(sha256sum "$VERIFY/$f" | cut -d' ' -f1)
  if [ "$a" = "$b" ]; then printf "      OK   %-30s %s\n" "$f" "${a:0:12}"; else printf "      FAIL %-30s\n" "$f"; fail=1; fi
done
[ "$fail" -eq 0 ] || { echo "[FAIL] 回读哈希不一致" >&2; exit 1; }
echo "      sha256(pkg): $(sha256sum "$PKG" | cut -d' ' -f1)"
echo "      size:        $(stat -c%s "$PKG") B"
echo ""
echo "产物: $PKG"
