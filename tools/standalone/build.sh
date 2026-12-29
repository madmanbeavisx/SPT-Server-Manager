#!/bin/sh
# Builds the downloads for Windows and Linux without Docker into artifacts/standalone, and the mods that their test
# needs into artifacts/smoke-mods. Needs Docker.
set -eu
cd "$(dirname "$0")/../.."
docker build -f docker/Dockerfile --target standalone -o artifacts/standalone .
spt=$(sed -n 's/^FROM \(ghcr[^ ]*\) AS spt$/\1/p' docker/Dockerfile)
docker build --build-arg "SPT_IMAGE=$spt" -o artifacts/smoke-mods tests/container/crash-mod
