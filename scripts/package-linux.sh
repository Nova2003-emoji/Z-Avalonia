#!/usr/bin/env bash
# Build Linux x64 NativeAOT (or self-contained) slim .tar.gz archive for ZCode Avalonia.
#
# Examples:
#   ./scripts/package-linux.sh
#   ./scripts/package-linux.sh --version 0.1.6 --publish-mode aot --output dist/installers
#   ./scripts/package-linux.sh --publish-mode self-contained --portable

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"
AVALONIA_DIR="${REPO_ROOT}/zcode-avalonia"
PROPS_FILE="${AVALONIA_DIR}/Directory.Build.props"
APP_PROJ="${AVALONIA_DIR}/src/ZCode.App/ZCode.App.csproj"

VERSION=""
OUTPUT_DIR="${REPO_ROOT}/dist/installers"
PUBLISH_MODE="aot"
PORTABLE="false"

usage() {
  cat <<'EOF'
Usage: ./scripts/package-linux.sh [OPTIONS]

Build a Linux x64 NativeAOT (or self-contained) slim .tar.gz package and SHA256SUMS-linux.txt.

Options:
  --version <ver>                  Release version (default: <Version> in Directory.Build.props)
  --output <dir>                   Output directory (default: dist/installers)
  --publish-mode <aot|self-contained>
                                   .NET publish mode (default: aot)
  --portable                       Bundle portable.flag and empty data/ directory inside tarball
  --no-portable                    Do not bundle portable.flag (default; uses ~/.zcode unless created)
  -h, --help                       Show this help message
EOF
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --version)
      [[ $# -ge 2 ]] || { echo "[error] --version requires a value" >&2; exit 2; }
      VERSION="$2"
      shift 2
      ;;
    --output)
      [[ $# -ge 2 ]] || { echo "[error] --output requires a value" >&2; exit 2; }
      OUTPUT_DIR="$2"
      shift 2
      ;;
    --publish-mode)
      [[ $# -ge 2 ]] || { echo "[error] --publish-mode requires a value" >&2; exit 2; }
      PUBLISH_MODE="$2"
      shift 2
      ;;
    --portable)
      PORTABLE="true"
      shift
      ;;
    --no-portable)
      PORTABLE="false"
      shift
      ;;
    -h|--help)
      usage
      exit 0
      ;;
    *)
      echo "[error] Unknown argument: $1" >&2
      usage >&2
      exit 2
      ;;
  esac
done

case "${PUBLISH_MODE}" in
  aot|self-contained) ;;
  *)
    echo "[error] Invalid --publish-mode '${PUBLISH_MODE}'. Expected 'aot' or 'self-contained'." >&2
    exit 2
    ;;
esac

if [[ -z "${VERSION}" ]]; then
  if [[ -f "${PROPS_FILE}" ]]; then
    VERSION="$(sed -n 's/.*<Version>\([^<]*\)<\/Version>.*/\1/p' "${PROPS_FILE}" | head -n 1 | tr -d '[:space:]')"
  fi
  if [[ -z "${VERSION}" ]]; then
    echo "[error] Unable to resolve <Version> from ${PROPS_FILE}; pass --version <ver>." >&2
    exit 1
  fi
fi
VERSION="${VERSION#v}"
VERSION="${VERSION#V}"

mkdir -p "${OUTPUT_DIR}"
OUTPUT_DIR="$(cd "${OUTPUT_DIR}" && pwd)"

PKG_ROOT_NAME="ZCode-Avalonia-${VERSION}-linux-x64-slim"
TARBALL_NAME="${PKG_ROOT_NAME}.tar.gz"
TARBALL_PATH="${OUTPUT_DIR}/${TARBALL_NAME}"
SUMS_PATH="${OUTPUT_DIR}/SHA256SUMS-linux.txt"

STAGE_ROOT="$(mktemp -d "${TMPDIR:-/tmp}/zcode-linux-pack.XXXXXX")"
cleanup() {
  rm -rf "${STAGE_ROOT}"
}
trap cleanup EXIT

APP_STAGE="${STAGE_ROOT}/${PKG_ROOT_NAME}"
mkdir -p "${APP_STAGE}"

echo "[pack] Version=${VERSION} PublishMode=${PUBLISH_MODE} Portable=${PORTABLE} Output=${OUTPUT_DIR}"

PUBLISH_ARGS=(
  publish "${APP_PROJ}"
  -c Release
  -r linux-x64
  "-p:Version=${VERSION}"
  -p:ZCodeIncludeDevHarnesses=false
  -p:TreatWarningsAsErrors=true
  -o "${APP_STAGE}"
)

if [[ "${PUBLISH_MODE}" == "aot" ]]; then
  PUBLISH_ARGS+=(
    -p:PublishAot=true
    -p:StripSymbols=true
  )
else
  PUBLISH_ARGS+=(
    --self-contained true
    -p:PublishAot=false
    -p:DebugSymbols=false
    -p:DebugType=None
  )
fi

echo "[build] Publishing ZCode.App for linux-x64 (${PUBLISH_MODE})..."
dotnet "${PUBLISH_ARGS[@]}"

# Strip debug symbols and any stale agent directory from staging.
find "${APP_STAGE}" -type f \( -name '*.pdb' -o -name '*.dbg' \) -delete
rm -rf "${APP_STAGE}/agent"

# Verify published output.
if [[ ! -f "${APP_STAGE}/ZCode.App" ]]; then
  echo "[error] Missing published executable: ${APP_STAGE}/ZCode.App" >&2
  exit 1
fi
chmod +x "${APP_STAGE}/ZCode.App"

if [[ ! -f "${APP_STAGE}/libe_sqlite3.so" ]]; then
  echo "[error] Missing SQLite native library: ${APP_STAGE}/libe_sqlite3.so" >&2
  exit 1
fi

LEGACY_HOSTD="$(find "${APP_STAGE}" -maxdepth 2 -name 'zcode-hostd*' -print)"
if [[ -n "${LEGACY_HOSTD}" ]]; then
  echo "[error] Unexpected legacy hostd binary found:" >&2
  echo "${LEGACY_HOSTD}" >&2
  exit 1
fi

# Include repository license, notice, and Linux quickstart instructions.
cp -f "${REPO_ROOT}/LICENSE" "${APP_STAGE}/LICENSE"
cp -f "${REPO_ROOT}/NOTICE" "${APP_STAGE}/NOTICE"

cat > "${APP_STAGE}/README-LINUX.txt" <<EOF
ZCode Avalonia ${VERSION} (Linux x64 Slim)
==========================================

Quick Start
-----------
1. Extract the archive and run the desktop client:
     tar -xzf ${TARBALL_NAME}
     cd ${PKG_ROOT_NAME}
     ./ZCode.App

Connecting a ZCode Agent (Slim Package)
---------------------------------------
This slim package contains the native ZCode Avalonia desktop client and in-process
.NET host (no bundled ZCode Agent). On startup, the client automatically looks for
an existing local ZCode installation or cached agent runtime.

To point explicitly to an agent binary or Node.js bundle:
  export ZCODE_AGENT_ENTRY="/path/to/zcode-agent"   # or /path/to/zcode.cjs
  export ZCODE_AGENT_NODE="/path/to/node"           # optional, for .cjs/.js/.mjs entries
  ./ZCode.App

Portable Mode (Optional)
------------------------
By default, ZCode Avalonia reads and writes ~/.zcode and ~/.local/state/zcode-gui.
To isolate all settings, SQLite databases, plugins, and state inside ./data/:
  - Create an empty file named "portable.flag" next to ./ZCode.App, OR
  - Launch with: ./ZCode.App --portable
  - Or set:      ZCODE_PORTABLE=1 ./ZCode.App

Delete "portable.flag" to return to the standard user profile (~/.zcode).

License & Notices
-----------------
Apache License 2.0 — see LICENSE and NOTICE in this directory.
EOF

if [[ "${PORTABLE}" == "true" ]]; then
  cat > "${APP_STAGE}/portable.flag" <<'EOF'
ZCode Avalonia Portable Mode Marker
Keep this file next to ZCode.App to store all settings, sessions, SQLite DB, plugins, and state under ./data/.
Delete this file to use the standard user profile (~/.zcode).
EOF
  mkdir -p "${APP_STAGE}/data"
fi

echo "[pack] Creating ${TARBALL_PATH}..."
rm -f "${TARBALL_PATH}"
tar -C "${STAGE_ROOT}" -czf "${TARBALL_PATH}" "${PKG_ROOT_NAME}"

if [[ ! -f "${TARBALL_PATH}" ]]; then
  echo "[error] Expected tarball was not produced: ${TARBALL_PATH}" >&2
  exit 1
fi

(
  cd "${OUTPUT_DIR}"
  sha256sum "${TARBALL_NAME}" > "${SUMS_PATH}"
)

TARBALL_SIZE="$(du -h "${TARBALL_PATH}" | awk '{print $1}')"
EXE_SIZE="$(du -h "${APP_STAGE}/ZCode.App" | awk '{print $1}')"
SHA256_VAL="$(awk '{print $1}' "${SUMS_PATH}")"

echo "[verify] OK: ZCode.App (${EXE_SIZE}) + libe_sqlite3.so (0 legacy hostd)"
echo "[done] ${TARBALL_NAME} (${TARBALL_SIZE})  sha256=${SHA256_VAL}"
echo "[done] Checksums written to ${SUMS_PATH}"
