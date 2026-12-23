#!/usr/bin/env bash
# Runs INSIDE a clean container (packaging/appimage-test.sh mounts it with the AppImage and smoke-test.sh): installs
# what a desktop of that distro has and a bare container lacks (an X screen to draw on, a session bus, fonts, ICU, OpenSSL),
# then runs the image with smoke-test.sh. The image is given nothing else: what it needs beyond a desktop's own
# libraries, it must carry. Exit 0 = everything passed.
set -uo pipefail
. /etc/os-release
if command -v apt-get > /dev/null; then
    export DEBIAN_FRONTEND=noninteractive
    apt-get update -qq > /dev/null
    icu=$(apt-cache search --names-only '^libicu[0-9]+$' | cut -d' ' -f1 | sort -V | tail -1)
    ssl=$(apt-cache search --names-only '^libssl3(t64)?$' | cut -d' ' -f1 | sort | tail -1)
    apt-get install -y -q xvfb xauth dbus libarchive-tools fontconfig fonts-dejavu-core libx11-6 libice6 libsm6 "$icu" "$ssl" > /tmp/install.log 2>&1
elif command -v dnf > /dev/null; then
    dnf install -y -q xorg-x11-server-Xvfb xorg-x11-xauth dbus-daemon bsdtar fontconfig dejavu-sans-fonts libX11 libICE libSM libicu openssl-libs findutils procps-ng > /tmp/install.log 2>&1
elif command -v pacman > /dev/null; then
    pacman -Sy --noconfirm --needed xorg-server-xvfb xorg-xauth dbus libarchive fontconfig ttf-dejavu libx11 libice libsm icu openssl > /tmp/install.log 2>&1
elif command -v zypper > /dev/null; then
    zypper -n -q install xorg-x11-server-Xvfb xauth dbus-1-daemon bsdtar fontconfig dejavu-fonts libX11-6 libICE6 libSM6 libicu-devel libopenssl3 findutils procps > /tmp/install.log 2>&1
else
    echo "FAIL no package manager this check knows on $PRETTY_NAME"; exit 1
fi || { tail -25 /tmp/install.log; echo "FAIL the desktop's packages could not be installed on $PRETTY_NAME"; exit 1; }
echo "on $PRETTY_NAME (glibc $(ldd --version 2>&1 | head -1 | grep -o '[0-9.]*$'))"

cp /tmp/wicked.AppImage /root/WickedIDE.AppImage && chmod +x /root/WickedIDE.AppImage
# xvfb-run is Debian's script; where a distro has none, the screen is started here.
if command -v xvfb-run > /dev/null; then
    xvfb-run -a dbus-run-session -- /tmp/smoke-test.sh /root/WickedIDE.AppImage
else
    Xvfb :99 -screen 0 1440x900x24 > /dev/null 2>&1 &
    screen=$!
    sleep 2
    DISPLAY=:99 dbus-run-session -- /tmp/smoke-test.sh /root/WickedIDE.AppImage
    rc=$?
    kill "$screen" 2> /dev/null
    exit $rc
fi
