#!/usr/bin/env bash
# Bump the ZCode GUI version in every place the app/package reads it.
#
# Usage:
#   tools/bump-version.sh              # patch +1 (0.2.0 -> 0.2.1)
#   tools/bump-version.sh 0.3.0        # explicit version
#   tools/bump-version.sh --show       # print current version
#
# Rule (user preference): every build/release gets a new version. Run this before
# `cargo build --release` / packaging, then rebuild and update dist artifacts.
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CARGO_TOML="$REPO_ROOT/src-tauri/Cargo.toml"
CARGO_LOCK="$REPO_ROOT/src-tauri/Cargo.lock"
TAURI_CONF="$REPO_ROOT/src-tauri/tauri.conf.json"

current="$(sed -n 's/^version = "\([0-9][0-9.]*\)"$/\1/p' "$CARGO_TOML" | head -1)"
[ -n "$current" ] || { echo "cannot read version from $CARGO_TOML" >&2; exit 1; }

if [ "${1:-}" = "--show" ] || [ "${1:-}" = "-s" ]; then
  echo "$current"
  exit 0
fi

next="${1:-}"
if [ -z "$next" ]; then
  IFS=. read -r major minor patch <<<"$current"
  next="$major.$minor.$((patch + 1))"
fi
if ! [[ "$next" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
  echo "invalid version: $next (expected X.Y.Z)" >&2
  exit 2
fi

python3 - "$CARGO_TOML" "$TAURI_CONF" "$CARGO_LOCK" "$next" <<'PY'
import json, os, re, stat, sys, tempfile
cargo, conf, lock, version = sys.argv[1], sys.argv[2], sys.argv[3], sys.argv[4]


def read(path):
    try:
        with open(path, encoding="utf-8") as f:
            return f.read()
    except OSError as e:
        raise SystemExit(f"cannot read {path}: {e}")


# Compute and validate every replacement before writing anything, so a bad or
# missing file aborts with all three files untouched instead of leaving a
# half-bumped tree behind.
s, n = re.subn(r'(?m)^version = "[0-9][0-9.]*"$', f'version = "{version}"', read(cargo), count=1)
if n != 1:
    raise SystemExit(f"cannot update version in {cargo}")
c2, n = re.subn(r'("version"\s*:\s*")[0-9][0-9.]*(")', rf'\g<1>{version}\g<2>', read(conf), count=1)
if n != 1:
    raise SystemExit(f"cannot update version in {conf}")
try:
    json.loads(c2)
except json.JSONDecodeError as e:
    raise SystemExit(f"invalid JSON after version update in {conf}: {e}")
# CI builds with --locked, so the workspace package version in Cargo.lock must
# match Cargo.toml. Update only the zcode-gui package entry.
l2, n = re.subn(
    r'(?m)^(\[\[package\]\]\nname = "zcode-gui"\nversion = ")[0-9][0-9.]*("$)',
    rf'\g<1>{version}\g<2>', read(lock), count=1)
if n != 1:
    raise SystemExit(f"cannot update zcode-gui version in {lock}")


def write_atomic(path, text):
    # Write next to the target and rename, so a failed/interrupted write never
    # truncates the original file.
    d = os.path.dirname(os.path.abspath(path))
    fd, tmp = tempfile.mkstemp(dir=d, prefix=".bump-version.", suffix=".tmp")
    try:
        with os.fdopen(fd, "w", encoding="utf-8") as f:
            f.write(text)
        os.chmod(tmp, stat.S_IMODE(os.stat(path).st_mode))
        os.replace(tmp, path)
    except BaseException:
        try:
            os.unlink(tmp)
        except OSError:
            pass
        raise


for path, text in ((cargo, s), (conf, c2), (lock, l2)):
    write_atomic(path, text)
PY

echo "version: $current -> $next"
echo "synced: src-tauri/Cargo.toml, src-tauri/Cargo.lock, src-tauri/tauri.conf.json"
echo "next: rebuild (cargo xwin build --release ...) and repackage dist/windows/ZCode-GUI-$next-win-x64.zip"
