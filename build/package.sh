#!/usr/bin/env bash
# Maintainer script: builds the ready-to-install mod into release/VRoidDiva.zip.
# Players never need to run this; they download the zip.
# Requirements: .NET 8 SDK and the MinGW-w64 cross compiler (x86_64-w64-mingw32-gcc).
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
out="$root/artifacts/VRoidDiva"
rm -rf "$root/artifacts"
mkdir -p "$out/converter" "$out/avatars" "$root/release"
# Build stamp shown in both logs: the commit plus the time, so a stale download is easy to spot.
build_id="$(git -C "$root" rev-parse --short HEAD 2>/dev/null || echo local)-$(date -u +%Y%m%d%H%M)"

x86_64-w64-mingw32-gcc -O2 -Wall -shared -static -s -DVRD_BUILD_ID="\"$build_id\"" \
    -o "$out/VRoidDiva.dll" "$root/src/VRoidDivaLoader/loader.c" "$root/src/VRoidDivaLoader/morph.c" "$root/src/VRoidDivaLoader/hook.c" -luser32 -lgdi32

dotnet publish "$root/src/VRoidDiva.Converter" -c Release -r win-x64 --self-contained \
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
    -p:EnableCompressionInSingleFile=true -p:DebugType=none -p:BuildId="$build_id" -o "$root/artifacts/publish"
cp "$root/artifacts/publish/VRoidDivaConverter.exe" "$out/converter/"

cp "$root/mod/VRoidDiva/config.toml" "$out/"
cp "$root/mod/VRoidDiva/avatars/README.txt" "$out/avatars/"
cp "$root/README.md" "$out/README.md"
cp "$root/THIRD-PARTY-NOTICES.txt" "$out/"

python3 - "$root/artifacts" "$root/release/VRoidDiva.zip" <<'PY'
import os, sys, zipfile
src, dst = sys.argv[1], sys.argv[2]
with zipfile.ZipFile(dst, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as z:
    base = os.path.join(src, "VRoidDiva")
    for folder, _, files in os.walk(base):
        for name in sorted(files):
            path = os.path.join(folder, name)
            z.write(path, os.path.relpath(path, src))
    # Keep the empty avatars folder visible even if README is removed.

print("wrote", dst, os.path.getsize(dst), "bytes")
PY
echo "build $build_id"
