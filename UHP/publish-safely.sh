#!/bin/sh
# Publishes UHP.Desktop to publish/ the same way package-portable.ps1's own
# first step does, with a hard guarantee around it: publish/data (the
# user's real portable VM configs/settings/disks, once portable.flag or an
# existing data\ folder opts this bundle into portable mode - see
# AppPaths.ResolveAppDataDir) must come out byte-for-byte identical to how
# it went in. `dotnet publish` has never been observed to touch it (it only
# copies its own known build-output files into the target directory), but
# "never observed to" is not the same guarantee as this script actually
# checking every time - which is the whole point of adding it, rather than
# continuing to trust that behavior implicitly.
set -euo pipefail
cd "$(dirname "$0")"

PUBLISH_DIR="publish"
DATA_DIR="$PUBLISH_DIR/data"

# refactor/rename-uhp: refuse if the pre-rename ../QemuManager/publish/data
# (the user's real local data) still exists and this folder's own
# publish/data does not yet - that is the "layout not migrated" state
# scripts/migrate-local-layout.ps1 exists to fix by hand. Publishing here
# first would otherwise silently create a brand-new, EMPTY publish/data
# right next to the old one that still has the real data.
OLD_LEGACY_DATA_DIR="../QemuManager/publish/data"
if [ -d "$OLD_LEGACY_DATA_DIR" ] && [ ! -d "$DATA_DIR" ]; then
    echo "FAIL: found '$OLD_LEGACY_DATA_DIR' (your real data) but no '$DATA_DIR' yet." >&2
    echo "Run scripts/migrate-local-layout.ps1 first - do not publish here, which would" >&2
    echo "otherwise create an empty $DATA_DIR instead of moving your real one." >&2
    exit 1
fi

# Hashes every file under $DATA_DIR. Two failure modes this must never
# have, found while auditing every publish/build script for the same
# class of bug (refactor/rename-uhp): (1) no `xargs` anywhere, and
# `find ... -print0` / `read -r -d ''` throughout, not a bare
# `for f in $(find ...)` or an unquoted `-exec ... {} +` - a path
# containing a space (confirmed directly: WebView2's own profile cache
# under data/webview2 has ~99 of them, e.g. "Code Cache") must never be
# silently split into two bogus, nonexistent paths. (2) any md5sum
# failure (file deleted mid-run, permission denied, anything) aborts the
# whole script via `exit 1` instead of being silently absorbed - the
# previous version's `-exec sh -c '... md5sum ... | cut ...'` reported
# the exit status of `cut` (which always succeeds, even on empty input),
# never md5sum's own, so a file that failed to hash would silently
# snapshot as an empty hash instead of failing the guard; if it failed
# to hash the exact same way both before and after, "before == after"
# would then be true despite the file's real content never actually
# having been checked either time.
snapshot() {
    if [ ! -d "$DATA_DIR" ]; then
        return 0
    fi
    file_list=$(mktemp)
    find "$DATA_DIR" -type f -print0 > "$file_list"
    count=0
    while IFS= read -r -d '' f; do
        hash=$(md5sum "$f") || { echo "FAIL: could not hash '$f'" >&2; rm -f "$file_list"; exit 1; }
        printf '%s %s\n' "$f" "${hash%% *}"
        count=$((count + 1))
    done < "$file_list"
    rm -f "$file_list"
    echo "($count file(s) under $DATA_DIR hashed)" >&2
}

BEFORE=$(snapshot | sort)

echo "Publishing UHP.Desktop (Release) to '$PUBLISH_DIR'..."
dotnet publish UHP.Desktop/UHP.Desktop.csproj -c Release -o "$PUBLISH_DIR"

AFTER=$(snapshot | sort)

if [ "$BEFORE" != "$AFTER" ]; then
    echo ""
    echo "FAIL: $DATA_DIR changed during publish - this should never happen." >&2
    echo "--- before ---" >&2
    echo "$BEFORE" >&2
    echo "--- after ---" >&2
    echo "$AFTER" >&2
    exit 1
fi

echo ""
echo "OK: $DATA_DIR is unchanged ($(echo "$BEFORE" | grep -c . 2>/dev/null || echo 0) files checksummed before and after)."

# `dotnet publish` only ever adds/overwrites files - it never removes one
# left over from an earlier build that this build no longer produces.
# Confirmed directly: QemuManager.exe/QemuManager.pdb (from before the
# QemuManager -> UHP rename) survived untouched in publish/ through every
# `dotnet publish` run since, well after the project itself started
# producing UHP.Desktop.exe/UHP.Desktop.pdb instead. Clean that up here:
# publish a second, throwaway copy to an empty directory to get the
# definitive, authoritative set of files this exact build actually
# produces, then recycle anything sitting in publish/ that is not in that
# set - except publish/data (the real guard above, never touched here),
# portable.flag, publish/riscv-emu/, and publish/qemu/, none of which
# `dotnet publish` (or this script) ever writes in the first place - all
# four are written only by package-portable.ps1 (its own Copy-Item/
# robocopy calls), so their absence from a plain `dotnet publish` output
# says nothing about whether they are stale.
echo ""
echo "Checking for stale file(s) no longer produced by this build..."

CLEAN_PUBLISH_DIR=$(mktemp -d)
dotnet publish UHP.Desktop/UHP.Desktop.csproj -c Release -o "$CLEAN_PUBLISH_DIR" >/dev/null
FRESH_FILES=$(cd "$CLEAN_PUBLISH_DIR" && find . -type f | sed 's|^\./||' | sort)
rm -rf "$CLEAN_PUBLISH_DIR"

CURRENT_FILES=$(cd "$PUBLISH_DIR" && find . -type f \
    -not -path './data' -not -path './data/*' \
    -not -path './riscv-emu' -not -path './riscv-emu/*' \
    -not -path './qemu' -not -path './qemu/*' \
    -not -name 'portable.flag' \
    | sed 's|^\./||' | sort)

FRESH_LIST=$(mktemp)
CURRENT_LIST=$(mktemp)
printf '%s\n' "$FRESH_FILES" | grep -v '^$' > "$FRESH_LIST" || true
printf '%s\n' "$CURRENT_FILES" | grep -v '^$' > "$CURRENT_LIST" || true
STALE_FILES=$(comm -23 "$CURRENT_LIST" "$FRESH_LIST")
rm -f "$FRESH_LIST" "$CURRENT_LIST"

if [ -n "$STALE_FILES" ]; then
    echo "Stale (sending to the Recycle Bin, never deleted outright):"
    printf '%s\n' "$STALE_FILES" | while IFS= read -r rel; do
        [ -z "$rel" ] && continue
        echo "  - $rel"
    done
    WIN_PUBLISH_DIR=$(cd "$PUBLISH_DIR" && pwd -W)
    printf '%s\n' "$STALE_FILES" | sed "s|^|$WIN_PUBLISH_DIR/|" | powershell.exe -NoProfile -Command '
        Add-Type -AssemblyName Microsoft.VisualBasic
        $input | ForEach-Object {
            $p = $_
            if ($p -and (Test-Path -LiteralPath $p)) {
                try {
                    [Microsoft.VisualBasic.FileIO.FileSystem]::DeleteFile($p, "OnlyErrorDialogs", "SendToRecycleBin")
                    Write-Output "recycled: $p"
                } catch {
                    Write-Error "FAILED to recycle: $p - $($_.Exception.Message)"
                }
            }
        }
    '
else
    echo "None found."
fi
