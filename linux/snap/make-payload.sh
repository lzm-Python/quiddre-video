#!/bin/bash
# 造 snap 的 payload：自包含发布 + 入口脚本 + desktop/图标/元数据
set -e
REPO_ROOT=$(cd "$(dirname "$0")/../.." && pwd)
OUT="$REPO_ROOT/linux/snap/payload"
VER=${1:-2.5.3}
export DOTNET_ROOT=${DOTNET_ROOT:-/home/user/.dotnet}
export PATH="$DOTNET_ROOT:$PATH"

rm -rf "$OUT"
mkdir -p "$OUT/usr/bin" "$OUT/usr/lib/quiddre-video" "$OUT/share/applications" \
         "$OUT/share/metainfo" "$OUT/share/mime/packages" "$OUT/share/icons/hicolor"
dotnet publish "$REPO_ROOT/QuiddreCore/QuiddreCore.csproj" -c Release -r linux-x64 --self-contained true -o "$OUT/usr/lib/quiddre-video" -v q
rm -f "$OUT/usr/lib/quiddre-video"/*.pdb
cp -a "$REPO_ROOT/pages" "$OUT/usr/lib/quiddre-video/pages"

cat > "$OUT/usr/bin/quiddre-video" <<'WRAP'
#!/bin/sh
BASE=${SNAP}/usr/lib/quiddre-video
export LD_LIBRARY_PATH="$BASE/lib:$BASE:$LD_LIBRARY_PATH"
export PATH="$BASE:$PATH"
exec "$BASE/quiddre-core" --browser "$@"
WRAP
chmod +x "$OUT/usr/bin/quiddre-video"

sed 's#^Exec=.*#Exec=quiddre-video %f#' "$REPO_ROOT/linux/quiddre-video.desktop" > "$OUT/share/applications/quiddre-video.desktop"
cp "$REPO_ROOT/linux/org.quiddre.QuiddreVideo.metainfo.xml" "$OUT/share/metainfo/"
cp "$REPO_ROOT/linux/org.quiddre.QuiddreVideo.mime.xml" "$OUT/share/mime/packages/"
for s in 16 24 32 48 64 128 256 512; do
  mkdir -p "$OUT/share/icons/hicolor/${s}x${s}/apps"
  cp "$REPO_ROOT/linux/icons/quiddre-video-${s}.png" "$OUT/share/icons/hicolor/${s}x${s}/apps/quiddre-video.png"
done
echo "payload 好了：$OUT"
