#!/bin/sh
# Flatpak 里的入口：把 ffmpeg-full 扩展和自带 ffmpeg 都放进 PATH，再起内核并开浏览器
BASE=/app/lib/quiddre-video
for ext in /app/lib/ffmpeg /usr/lib/extensions/org.freedesktop.Platform.ffmpeg-full/*; do
  [ -d "$ext" ] && PATH="$ext:$ext/bin:$PATH" && LD_LIBRARY_PATH="$ext/lib:$LD_LIBRARY_PATH"
done
export PATH LD_LIBRARY_PATH
export DOTNET_BUNDLE_EXTRACT_BASE_DIR=${XDG_CACHE_HOME:-$HOME/.cache}/quiddre-video
exec "$BASE/quiddre-core" --browser "$@"
