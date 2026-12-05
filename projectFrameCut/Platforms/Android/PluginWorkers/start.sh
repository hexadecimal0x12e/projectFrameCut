#!/system/bin/sh
set -eu
export PATH=/system/bin
umask 077

allow_non_shell=0
stage_root=/data/local/tmp
if [ "$#" -eq 0 ]; then
    root=$(dirname "$0")
    config="$root/launch.conf"
    if [ ! -r "$config" ] || ! {
        IFS= read -r launch && IFS= read -r digest && { IFS= read -r native_dir || native_dir=; }
    } < "$config"; then
        echo "Open projectFrameCut to prepare an Android worker launch and retry." >&2
        exit 2
    fi
    if [ -f "$root/allow-non-shell" ]; then allow_non_shell=1; fi
else
    case "$#" in 2|3|4|5) ;; *) exit 2 ;; esac
    launch=$1
    digest=$2
    allow_non_shell=${3:-0}
    stage_root=${4:-/data/local/tmp}
    native_dir=${5:-}
fi
case "$allow_non_shell" in 0|1) ;; *) exit 2 ;; esac
case "$launch" in /storage/*/Android/data/*/files/PluginWorkers/launches/*) ;; *) exit 2 ;; esac
session=${launch##*/}
case "$session" in *[!0-9a-f]*|'') exit 2 ;; esac
[ "${#session}" -eq 32 ] || exit 2
case "$digest" in *[!0-9a-f]*|'') exit 2 ;; esac
[ "${#digest}" -eq 64 ] || exit 2
uid=$(id -u)
if [ "$uid" -ne 2000 ] && [ "$allow_non_shell" != 1 ]; then
    echo "The worker needs ADB shell (UID 2000). The current UID is $uid." >&2
    echo "Allow non-shell Android workers in Security settings or launch from ADB shell (UID 2000)." >&2
    exit 1
fi
if [ ! -r "$launch/key" ]; then
    echo "No worker launch key is available. Open projectFrameCut to prepare a worker and retry." >&2
    exit 1
fi
if ! : >> "$launch/worker-host.log"; then
    echo "The worker launcher cannot write to the worker directory in Android/data (UID $uid)." >&2
    exit 1
fi
if ! mkdir "$launch/starting"; then
    echo "A launch is already in progress, or the launcher cannot write to the worker directory." >&2
    exit 1
fi

trap '' HUP
(
    stage=
    trap 'if [ -n "$stage" ]; then rm -rf -- "$stage"; fi; rm -f -- "$launch/ready"; rmdir "$launch/starting"' EXIT
    fail() {
        printf '%s\n' "$1" > "$launch/error"
        echo "$1" >&2
        exit 1
    }
    rm -f -- "$launch/error" "$launch/ready" "$launch/ready.tmp"
    # A short private directory also keeps worker-to-worker Unix pipe names within sun_path.
    stage=$(mktemp -d "$stage_root/pjfc.XXXXXX") || fail "Cannot create the Android worker execution directory."
    archive="$launch/../../runtimes/$digest.zip"
    cp -- "$archive" "$stage/runtime.zip" || fail "The worker launcher cannot read the Android worker package (UID $uid)."
    actual=$(sha256sum "$stage/runtime.zip" | cut -d ' ' -f 1)
    [ "$actual" = "$digest" ] || fail "The Android worker package checksum is invalid. Refresh the package in projectFrameCut."
    unzip -oq "$stage/runtime.zip" -d "$stage" || fail "Cannot extract the Android worker package."
    rm -- "$stage/runtime.zip"
    if [ -f "$stage/apk-native-libraries.txt" ]; then
        case "$native_dir" in /*) ;; *) fail "The installed Android native library directory is unavailable." ;; esac
        # The standalone host probes its own directory for native entries in .deps.json.
        while IFS= read -r library; do
            case "$library" in
                *[!A-Za-z0-9._+-]*) fail "Invalid Android worker library name." ;;
                lib*.so) ;;
                *) fail "Invalid Android worker library name." ;;
            esac
            [ -r "$native_dir/$library" ] || fail "Cannot read the installed Android worker library $library (UID $uid)."
            ln -s -- "$native_dir/$library" "$stage/$library" || fail "Cannot link the Android worker library $library."
        done < "$stage/apk-native-libraries.txt"
    fi
    chmod 700 "$stage/pjfc-android-worker"
    ln -s libssl.so "$stage/libssl.so.3"
    export LD_LIBRARY_PATH="$stage${native_dir:+:$native_dir}" TMPDIR="$stage" DOTNET_OPENSSL_VERSION_OVERRIDE=3 DOTNET_EnableDiagnostics=0
    "$stage/pjfc-android-worker" serve "$launch" "$digest" || fail "The Android worker AppHost exited with status $?. See worker-host.log."
) < /dev/null >> "$launch/worker-host.log" 2>&1 &
