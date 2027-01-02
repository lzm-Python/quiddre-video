#!/bin/bash
# 用已发布（自包含）的 Linux 目录做 AppImage：不依赖系统 dotnet，也不需要 root。
#   ./build-appimage.sh <publish目录> <输出目录> [版本]
set -e
SRC=${1:?发布目录，例如 /tmp/q253/pub-sc}
OUT=${2:?输出目录}
VER=${3:-2.5.3}
REPO_ROOT=$(cd "$(dirname "$0")/../.." && pwd)

APPDIR=$(mktemp -d)
chmod 755 "$APPDIR"          # mktemp 默认 700，appimagetool 会当成"别人进不来"直接报错
trap 'rm -rf "$APPDIR"' EXIT
mkdir -p "$APPDIR/usr/bin" "$APPDIR/usr/lib/quiddre-video" "$APPDIR/usr/share/applications" \
         "$APPDIR/usr/share/icons/hicolor" "$APPDIR/usr/share/metainfo" "$APPDIR/usr/share/mime/packages"

cp -a "$SRC/." "$APPDIR/usr/lib/quiddre-video/"
rm -f "$APPDIR/usr/lib/quiddre-video"/*.pdb
# 发布目录里 dll 带着 rwx 位，直接打进 AppImage 会被 appimagetool 判成"别人不能执行"，
# 统一放宽读权限，可执行文件补回 755
chmod -R a+rX "$APPDIR/usr/lib/quiddre-video"
find "$APPDIR/usr/lib/quiddre-video" -maxdepth 1 -type f -perm -u+x -exec chmod 755 {} +

cat > "$APPDIR/usr/bin/quiddre-video" <<'WRAP'
#!/bin/sh
HERE=$(dirname "$(readlink -f "$0")")
BASE="$HERE/../lib/quiddre-video"
export LD_LIBRARY_PATH="$BASE/lib:$BASE:$LD_LIBRARY_PATH"
export PATH="$BASE:$PATH"
exec "$BASE/quiddre-core" --browser "$@"
WRAP
chmod +x "$APPDIR/usr/bin/quiddre-video"

for s in 16 24 32 48 64 128 256 512; do
  d="$APPDIR/usr/share/icons/hicolor/${s}x${s}/apps"
  mkdir -p "$d"
  cp "$REPO_ROOT/linux/icons/quiddre-video-${s}.png" "$d/quiddre-video.png"
done
cp "$REPO_ROOT/linux/quiddre-video.desktop" "$APPDIR/usr/share/applications/"
cp "$REPO_ROOT/linux/org.quiddre.QuiddreVideo.metainfo.xml" "$APPDIR/usr/share/metainfo/"
cp "$REPO_ROOT/linux/org.quiddre.QuiddreVideo.xml" "$APPDIR/usr/share/mime/packages/"

# AppImage 根目录也得有一份 desktop 和 icon，桌面积成集成时才认得出
cp "$REPO_ROOT/linux/quiddre-video.desktop" "$APPDIR/quiddre-video.desktop"
cp "$REPO_ROOT/linux/icons/quiddre-video-256.png" "$APPDIR/quiddre-video.png"
ln -sf usr/bin/quiddre-video "$APPDIR/AppRun"

TOOL=${APPIMAGETOOL:-appimagetool}
if [ ! -x "$TOOL" ]; then
  echo "找不到 appimagetool，可用 APPIMAGETOOL=/path/to/appimagetool 指定" >&2
  exit 1
fi
mkdir -p "$OUT"
ARCH=x86_64 VERSION="$VER" "$TOOL" --no-appstream "$APPDIR" "$OUT/QuiddreVideo-${VER}-linux-x86_64.AppImage"
chmod +x "$OUT/QuiddreVideo-${VER}-linux-x86_64.AppImage"
ls -l "$OUT"/QuiddreVideo-*AppImage
