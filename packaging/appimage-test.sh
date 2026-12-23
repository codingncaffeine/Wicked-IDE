#!/usr/bin/env bash
# Runs the AppImage in clean containers of the distros Wicked names, each with only what a desktop of that distro
# has, and checks it with packaging/smoke-test.sh on a virtual screen. The in-container steps are
# packaging/appimage-check.sh.
#
# Usage: packaging/appimage-test.sh <WickedIDE-*.AppImage> [image ...]
#   default images: Debian 12 and 13, Ubuntu 22.04 and 24.04, Fedora, Arch, openSUSE Tumbleweed
#   WICKED_TEST_CPUS=16-23 keeps the containers on those processors (beside a gate or a test run on others).
# Exit: 0 every image passed | 1 something failed | 2 no container runtime
set -uo pipefail
cd "$(dirname "$0")/.."

image_file=$(realpath "${1:?usage: appimage-test.sh <WickedIDE-*.AppImage> [image ...]}")
shift
images=("$@")
(( ${#images[@]} )) || images=(docker.io/library/debian:bookworm docker.io/library/debian:trixie
                               docker.io/library/ubuntu:22.04 docker.io/library/ubuntu:24.04
                               docker.io/library/fedora:latest docker.io/library/archlinux:latest
                               docker.io/opensuse/tumbleweed:latest)
runtime=$(command -v podman || command -v docker || true)
[[ -n $runtime ]] || { echo "no podman/docker" >&2; exit 2; }

rc=0
passed=()
for image in "${images[@]}"; do
    printf '\n######## %s\n' "$image"
    if "$runtime" run --rm --network=host --cpus 4 --memory 8g \
        -v "$image_file":/tmp/wicked.AppImage:ro,Z \
        -v "$PWD/packaging/smoke-test.sh":/tmp/smoke-test.sh:ro,Z \
        -v "$PWD/packaging/appimage-check.sh":/tmp/appimage-check.sh:ro,Z \
        -e PIN="${WICKED_TEST_CPUS:-}" \
        "$image" sh -c 'if [ -n "$PIN" ] && command -v taskset > /dev/null; then exec taskset -c "$PIN" /tmp/appimage-check.sh; else exec /tmp/appimage-check.sh; fi'; then passed+=("$image"); else rc=1; fi
done
printf '\n'
if (( rc == 0 )); then echo "APPIMAGE TEST PASSED on ${#images[@]} images"; else echo "APPIMAGE TEST FAILED (passed on: ${passed[*]:-none})"; fi
exit $rc
