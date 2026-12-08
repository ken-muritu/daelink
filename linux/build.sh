#!/bin/sh
# Builds dist/Daelink-linux-x86_64.tar.gz: the app, the installer and the official scrcpy build (with adb).
# Usage: linux/build.sh [scrcpy version]
set -eu
v="${1:-${SCRCPY_VERSION:-5.0.1}}"
linux=$(dirname "$(readlink -f "$0")")
repo=$(dirname "$linux")
out="$linux/dist"
pkg="$out/Daelink"
rm -rf "${linux:?}/dist"
mkdir -p "$pkg/app"
cp -R "$linux/daelink" "$pkg/app/daelink"
find "$pkg/app" -name __pycache__ -type d -prune -exec rm -rf {} +
cp "$linux/packaging/daelink" "$linux/packaging/install.sh" "$linux/packaging/uninstall.sh" \
   "$linux/packaging/tech.daelus.daelink.policy" "$linux/packaging/51-daelink-android.rules" "$pkg/"
cp "$repo/assets/daelink.png" "$repo/LICENSE" "$repo/NOTICE" "$pkg/"
cp "$linux/README.md" "$pkg/README.md"
chmod +x "$pkg/daelink" "$pkg/install.sh" "$pkg/uninstall.sh"
name="scrcpy-linux-x86_64-v$v"
work=$(mktemp -d)
trap 'rm -rf "${work:?}"' EXIT
curl -fsSL -o "$work/$name.tar.gz" "https://github.com/Genymobile/scrcpy/releases/download/v$v/$name.tar.gz"
curl -fsSL -o "$work/SHA256SUMS.txt" "https://github.com/Genymobile/scrcpy/releases/download/v$v/SHA256SUMS.txt"
(cd "$work" && grep " $name.tar.gz\$" SHA256SUMS.txt | sha256sum -c -)
tar -xzf "$work/$name.tar.gz" -C "$pkg"
if [ ! -x "$pkg/$name/scrcpy" ] || [ ! -x "$pkg/$name/adb" ] || [ ! -f "$pkg/$name/scrcpy-server" ]; then
    echo "scrcpy/adb missing from the package" >&2
    exit 1
fi
curl -fsSL -o "$pkg/$name/LICENSE-scrcpy.txt" "https://raw.githubusercontent.com/Genymobile/scrcpy/v$v/LICENSE"
tar -czf "$out/Daelink-linux-x86_64.tar.gz" -C "$out" Daelink
ls -l "$out/Daelink-linux-x86_64.tar.gz"
