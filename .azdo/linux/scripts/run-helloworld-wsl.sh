#!/bin/bash
# Builds Examples/HelloWorld inside WSL with the bootstrap engine and verifies its output.
# Usage: run-helloworld-wsl.sh <Windows sources directory> <Windows logs directory>
set -euo pipefail

src="$(wslpath -u "$1")"
logs="$(wslpath -u "$2")"
work="$HOME/bxl-helloworld"

# Run from the distro's own filesystem rather than the Windows checkout under /mnt.
rm -rf "$work"
mkdir -p "$work"
cp -r "$src/Out/Selfhost/Dev" "$work/Dev"
cp -r "$src/Examples/HelloWorld" "$work/HelloWorld"
# Downloaded artifacts lose execute permissions; the engine restores them for its sandbox files.
chmod u+x "$work/Dev/bxl"

export BUILDXL_BIN="$work/Dev"
cd "$work/HelloWorld"

status=0
"$BUILDXL_BIN/bxl" /c:config.dsc /server- "/fingerprintSalt:*" /logoutput:FullOutputOnError || status=$?

mkdir -p "$logs"
cp -r Out/Logs/. "$logs/" || true

if [ "$status" -ne 0 ]; then
    exit "$status"
fi

diff -u <(printf 'Hello\nWorld\n') Out/Bin/file.out
