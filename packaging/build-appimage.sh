#!/usr/bin/env bash
# Builds WickedIDE-<ver>-x86_64.AppImage into packaging/out, from the publish folder packaging/build-release.sh left
# there (run that first). One file that runs on any current distro: mark it executable and start it.
#   ./WickedIDE-<ver>-x86_64.AppImage                    the window
#   ./WickedIDE-<ver>-x86_64.AppImage wickedd            the daemon      (or a link to the file named wickedd)
#   ./WickedIDE-<ver>-x86_64.AppImage wicked-cli ...     the command line (or a link named wicked-cli)
# The two tools it is built with are fetched once into ~/.cache/wicked-appimage-tools (WICKED_APPIMAGE_TOOLS) and
# checked against the sha256 pinned here; a file that does not match is not used. Check the result with
# packaging/smoke-test.sh, as every other artifact.
set -euo pipefail
cd "$(dirname "$0")/.."

VER=$(grep -oPm1 '(?<=<VersionPrefix>)[^<]+' Directory.Build.props)
OUT=${WICKED_OUT:-packaging/out}
PUB=$OUT/publish
ID=io.github.codingncaffeine.WickedIDE
TOOLS=${WICKED_APPIMAGE_TOOLS:-$HOME/.cache/wicked-appimage-tools}

[ -x "$PUB/wicked" ] && [ -x "$PUB/wickedd" ] || { echo "!! $PUB has no published app: run packaging/build-release.sh first" >&2; exit 3; }

# name, where it comes from, its sha256
fetch() {
    local name=$1 url=$2 sha=$3 file=$TOOLS/$1
    mkdir -p "$TOOLS"
    if [ ! -f "$file" ] || [ "$(sha256sum "$file" | cut -d' ' -f1)" != "$sha" ]; then
        echo "── fetching $name"
        curl -fsSL --retry 3 -o "$file.part" "$url"
        [ "$(sha256sum "$file.part" | cut -d' ' -f1)" = "$sha" ] || { rm -f "$file.part"; echo "!! $name does not match its pinned sha256: not used" >&2; exit 3; }
        mv "$file.part" "$file"
    fi
    chmod +x "$file"
}
fetch appimagetool-1.9.1-x86_64.AppImage \
    https://github.com/AppImage/appimagetool/releases/download/1.9.1/appimagetool-x86_64.AppImage \
    ed4ce84f0d9caff66f50bcca6ff6f35aae54ce8135408b3fa33abfc3cb384eb0
fetch runtime-20251108-x86_64 \
    https://github.com/AppImage/type2-runtime/releases/download/20251108/runtime-x86_64 \
    2fca8b443c92510f1483a883f60061ad09b46b978b2631c807cd873a47ec260d

APPDIR=$OUT/AppDir
LIB=$APPDIR/usr/lib/wicked-ide
rm -rf "$APPDIR"
mkdir -p "$LIB" "$APPDIR/usr/share/applications" "$APPDIR/usr/share/metainfo"
# The whole publish output, never a list of names: a narrowed copy builds cleanly and fails at launch.
cp -a "$PUB/." "$LIB/"
rm -rf "$LIB/README.txt" "$LIB/LICENSE" "$LIB/share"
cp "packaging/$ID.desktop" "$APPDIR/usr/share/applications/"
cp "packaging/$ID.desktop" "$APPDIR/"
cp "packaging/$ID.metainfo.xml" "$APPDIR/usr/share/metainfo/"
for size in 16 24 32 48 64 128 256 512; do
    install -Dm644 "packaging/icons/wicked-$size.png" "$APPDIR/usr/share/icons/hicolor/${size}x${size}/apps/$ID.png"
done
cp packaging/icons/wicked-256.png "$APPDIR/$ID.png"
ln -s "$ID.png" "$APPDIR/.DirIcon"

# The image is three programs: the name it was started by (a link to it), or its first word, says which.
cat > "$APPDIR/AppRun" <<'RUN'
#!/bin/sh
here=$(dirname "$(readlink -f "$0")")
lib=$here/usr/lib/wicked-ide
case "$(basename "${ARGV0:-wicked}")" in
    wickedd|wicked-cli) exec "$lib/$(basename "$ARGV0")" "$@" ;;
esac
case "${1:-}" in
    wickedd|wicked-cli) tool=$1; shift; exec "$lib/$tool" "$@" ;;
esac
exec "$lib/wicked" "$@"
RUN
chmod 755 "$APPDIR/AppRun"

echo "── AppImage v$VER"
IMAGE=$OUT/WickedIDE-$VER-x86_64.AppImage
rm -f "$IMAGE"
# The tool is an AppImage itself: unpacked and run, so building needs no FUSE (a container, a CI runner). It unpacks
# into a folder of ours, removed below: left to itself it leaves its unpacked copy in /tmp.
UNPACK=$(realpath "$OUT")/appimagetool-unpacked
mkdir -p "$UNPACK"
ARCH=x86_64 TMPDIR=$UNPACK "$TOOLS/appimagetool-1.9.1-x86_64.AppImage" --appimage-extract-and-run --no-appstream \
    --runtime-file "$TOOLS/runtime-20251108-x86_64" "$APPDIR" "$IMAGE" > "$OUT/appimagetool.log" 2>&1 \
    || { tail -20 "$OUT/appimagetool.log" >&2; rm -rf "$UNPACK"; echo "!! appimagetool failed" >&2; exit 3; }
rm -rf "$APPDIR" "$UNPACK" "$OUT/appimagetool.log"
chmod 755 "$IMAGE"
ls -sh1 "$IMAGE"
