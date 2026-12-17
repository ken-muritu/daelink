#!/bin/sh
# Fetches the pinned FreeRDP source (Apache-2.0) that provides the Remote Desktop engine. CI and local builds both use it.
set -e
TAG=3.34.2
DIR="$(cd "$(dirname "$0")" && pwd)/third_party/FreeRDP"
[ -d "$DIR/.git" ] && exit 0
mkdir -p "$(dirname "$DIR")"
git clone --depth 1 --branch "$TAG" https://github.com/FreeRDP/FreeRDP.git "$DIR"
# FreeRDP's own root build file sets the module namespace; ours does not, so set it in the module.
sed -i "0,/^android {/s//android {\n    namespace 'com.freerdp.freerdpcore'/" "$DIR/client/Android/Studio/freeRDPCore/build.gradle"
