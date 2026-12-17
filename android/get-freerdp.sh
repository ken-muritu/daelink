#!/bin/sh
# Fetches the pinned FreeRDP source (Apache-2.0) that provides the Remote Desktop engine. CI and local builds both use it.
set -e
TAG=3.34.2
DIR="$(cd "$(dirname "$0")" && pwd)/third_party/FreeRDP"
[ -d "$DIR/.git" ] && exit 0
mkdir -p "$(dirname "$DIR")"
git clone --depth 1 --branch "$TAG" https://github.com/FreeRDP/FreeRDP.git "$DIR"
