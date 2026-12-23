#!/usr/bin/env bash
# Builds the working tree into bin/wicked-dev the way a release is built (self-contained, linux-x64, the daemon and the
# command-line tool beside the window), to try it by hand:
#   tools/dev-build.sh && bin/wicked-dev/wicked
# The version line reads like 0.0.7-dev+<commit>: one patch above the last release, so the build never offers that
# release as an update to itself. A commit followed by "-dirty" means the tree had changes that were not committed.
#
# Everything is compiled in a folder of its own under scratch/, from nothing each time, so the tree's bin/ and obj/ are
# left alone (a build can run beside the tests) and no stale output can be published. The new build is started once,
# hidden, before it replaces the old one; a build that does not start is left in scratch/dev-build/out to look at.
# Do not run it while bin/wicked-dev/wicked is open: the script refuses to pull the files out from under it.
#   CPUS=0-7 tools/dev-build.sh     the processors to build on (default: the first quarter)
set -euo pipefail
cd "$(dirname "$0")/.."
root="$PWD"
[ -f scratch/env.sh ] && source scratch/env.sh

quarter=$(( $(nproc --all) / 4 )); [ "$quarter" -ge 1 ] || quarter=1
cpus="${CPUS:-0-$(( quarter - 1 ))}"
pin=(); command -v taskset > /dev/null && pin=(taskset -c "$cpus" nice -n 10)

last=$(grep -oPm1 '(?<=<VersionPrefix>)[^<]+' Directory.Build.props)
next="${last%.*}.$(( ${last##*.} + 1 ))"
commit=$(git rev-parse --short=12 HEAD)
[ -z "$(git status --porcelain --untracked-files=no)" ] || commit="$commit-dirty"

work="$root/scratch/dev-build"
out="$work/out"
rm -rf "$work/artifacts" "$out"
mkdir -p "$out"

echo "── publish $next-dev+$commit"
for project in Wicked.App Wicked.Daemon Wicked.Cli; do
    "${pin[@]}" dotnet publish "src/$project/$project.csproj" -c Release -r linux-x64 --self-contained true \
        --artifacts-path "$work/artifacts" -p:VersionPrefix="$next" -p:VersionSuffix=dev -p:SourceRevisionId="$commit" \
        -o "$out" -v q --nologo
done
rm -rf "$work/artifacts"

# The views must be compiled into the app: a publish that fell back to loading XAML at run time shows an empty window.
grep -qa CompiledAvaloniaXaml "$out/wicked.dll" || { echo "!! wicked.dll carries no compiled XAML; the old build stays" >&2; exit 3; }
for f in wicked wickedd wicked-cli; do [ -x "$out/$f" ] || { echo "!! $f is missing from the build; the old build stays" >&2; exit 3; }; done

# Started once where nobody sees or hears it: a sandbox with its own processes, display, session bus and profile, and no
# network, sound or input devices. It must say which build it is and open its window. The sandbox takes everything it
# started with it when it ends.
if command -v bwrap > /dev/null && command -v Xvfb > /dev/null && command -v dbus-run-session > /dev/null; then
    echo "── start it once, hidden"
    log="$work/start.log"
    rm -rf "$work/home"; mkdir -p "$work/home"
    timeout -k 5 60 bwrap --die-with-parent --unshare-pid --unshare-net --new-session \
        --ro-bind / / --dev /dev --proc /proc --tmpfs /tmp --tmpfs /run/user --tmpfs "$HOME" \
        --ro-bind "$root" "$root" --bind "$work" "$work" \
        --clearenv --setenv PATH /usr/bin --setenv HOME "$work/home" --setenv LANG C.UTF-8 --setenv XDG_RUNTIME_DIR /tmp/run \
        --setenv WICKED_HOME "$work/home/profile" --setenv WICKED_WAYLAND 0 --setenv WICKED_OFFLINE 1 \
        --setenv PULSE_SERVER unix:/nonexistent/wicked --setenv PIPEWIRE_REMOTE /nonexistent/wicked --setenv LIBGL_ALWAYS_SOFTWARE 1 \
        bash -c 'mkdir -m 700 /tmp/run
                 mkdir -m 1777 /tmp/.X11-unix    # the display server ends at once when it has nowhere to put its socket
                 # No GLX: drawn by the processor, so the graphics card and its driver are never touched from in here.
                 Xvfb :77 -screen 0 1280x1024x24 -nolisten tcp -extension GLX > /dev/null 2>&1 &
                 for _ in $(seq 1 50); do [ -S /tmp/.X11-unix/X77 ] && break; sleep 0.1; done
                 DISPLAY=:77 dbus-run-session --config-file="$1" "$2" > "$3" 2>&1 &
                 for _ in $(seq 1 150); do grep -q "Windowing:" "$3" 2> /dev/null && break; sleep 0.2; done
                 sleep 3' _ "$root/packaging/isolated-bus.conf" "$out/wicked" "$log" || true
    if ! grep -q "INF wicked $next-dev+$commit" "$log" || ! grep -q "Windowing:" "$log"; then
        echo "!! the new build did not start as $next-dev+$commit; the old build stays. See $log" >&2
        exit 4
    fi
    if grep -qE " ERR |Unhandled exception" "$log"; then
        echo "!! the new build logged an error while starting; the old build stays. See $log" >&2
        exit 4
    fi
    rm -rf "$work/home"
else
    echo "── not started here (bwrap, Xvfb or dbus-run-session is missing)"
fi

# A running copy reads its files as it needs them: swapped under it, it would meet the new build's halfway through.
for exe in /proc/[0-9]*/exe; do
    case "$(readlink "$exe" 2> /dev/null || true)" in
        "$root/bin/wicked-dev/"*) echo "!! bin/wicked-dev is running (process ${exe//[!0-9]/}). Close it and run this again; the new build waits in $out" >&2; exit 5 ;;
    esac
done

# The folder is swapped in one move, so bin/wicked-dev is never half old and half new.
mkdir -p bin
rm -rf bin/wicked-dev.old
[ -d bin/wicked-dev ] && mv bin/wicked-dev bin/wicked-dev.old
mv "$out" bin/wicked-dev
rm -rf bin/wicked-dev.old
echo "bin/wicked-dev is $next-dev+$commit ($(du -sh bin/wicked-dev | cut -f1))"
