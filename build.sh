#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
PROJ="${SCRIPT_DIR}/RedisAssetCache.csproj"
DIST_DIR="${SCRIPT_DIR}/dist"
VERSION="1.0.0"
DO_PACKAGE=0

for arg in "$@"; do
    case "${arg}" in
        --package) DO_PACKAGE=1 ;;
        -h|--help)
            echo "Usage: OPENSIM_LIB_DIR=/path/to/opensim/bin $0 [--package]"
            echo "  --package   Also create release archives in dist/RedisAssetCache-v${VERSION}.tar.gz (and .zip)"
            exit 0
            ;;
        *)
            echo "Unknown argument: ${arg}"
            exit 1
            ;;
    esac
done

LIB_DIR="${OPENSIM_LIB_DIR:-}"
if [[ -z "${LIB_DIR}" ]]; then
    if [[ -f "${SCRIPT_DIR}/refs/OpenSim.Framework.dll" ]]; then
        LIB_DIR="${SCRIPT_DIR}/refs"
    else
        echo "ERROR: OpenSim.Framework.dll not found in ${SCRIPT_DIR}/refs."
        echo "Either copy the required OpenSimulator 0.9.3+ DLLs into refs/ (see refs/README.md)"
        echo "or run with: OPENSIM_LIB_DIR=/path/to/opensim/bin $0"
        exit 1
    fi
fi

if [[ ! -d "${LIB_DIR}" ]]; then
    echo "ERROR: OPENSIM_LIB_DIR directory does not exist: ${LIB_DIR}"
    exit 1
fi
LIB_DIR="$(cd "${LIB_DIR}" && pwd)"

if [[ ! -f "${LIB_DIR}/OpenSim.Framework.dll" ]]; then
    echo "ERROR: OpenSim.Framework.dll not found in ${LIB_DIR}"
    exit 1
fi

echo "==> Building RedisAssetCache v${VERSION} (Release / net8.0)"
echo "    OpenSim libs: ${LIB_DIR}"

dotnet build "${PROJ}" -c Release -p:OpenSimLibDir="${LIB_DIR}"

OUT_DIR="${SCRIPT_DIR}/bin/Release/net8.0"
mkdir -p "${DIST_DIR}"
rm -rf "${DIST_DIR:?}"/*

# Copy compiled module + StackExchange.Redis dependency DLLs (skipping OpenSim core DLLs)
for dll in "${OUT_DIR}"/*.dll; do
    base="$(basename "${dll}")"
    if [[ -f "${LIB_DIR}/${base}" ]]; then
        echo "  Skipping OpenSim core DLL: ${base}"
        continue
    fi
    cp -v "${dll}" "${DIST_DIR}/"
done

cp -v "${SCRIPT_DIR}/RedisCache.ini.example" "${DIST_DIR}/"

if [[ "${DO_PACKAGE}" -eq 1 ]]; then
    STAGE_DIR="${DIST_DIR}/RedisAssetCache-v${VERSION}"
    rm -rf "${STAGE_DIR}"
    mkdir -p "${STAGE_DIR}/bin"

    cp "${DIST_DIR}"/*.dll "${STAGE_DIR}/bin/"
    for doc in README.md LICENSE CHANGELOG.md RedisCache.ini.example QA_CHECKLIST.md; do
        [[ -f "${SCRIPT_DIR}/${doc}" ]] && cp "${SCRIPT_DIR}/${doc}" "${STAGE_DIR}/"
    done

    tar -czf "${DIST_DIR}/RedisAssetCache-v${VERSION}.tar.gz" -C "${DIST_DIR}" "RedisAssetCache-v${VERSION}"
    if command -v zip >/dev/null 2>&1; then
        (cd "${DIST_DIR}" && zip -qr "RedisAssetCache-v${VERSION}.zip" "RedisAssetCache-v${VERSION}")
    fi
    rm -rf "${STAGE_DIR}"
    echo ""
    echo "==> Packaged release archive(s) in ${DIST_DIR}/"
fi

echo ""
echo "==> RedisAssetCache build complete! Ready-to-deploy files in: ${DIST_DIR}"
ls -lh "${DIST_DIR}"
