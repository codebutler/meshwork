#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/../.." && pwd)"

# Default RID matches the host Mac architecture
HOST_ARCH="$(uname -m)"
if [[ "${HOST_ARCH}" == "arm64" ]]; then
    RID="osx-arm64"
else
    RID="osx-x64"
fi

BUILD_DMG=false
INSTALL_APP=false
OUT_DIR="${REPO_ROOT}/dist"

while [[ $# -gt 0 ]]; do
    case "$1" in
        --rid)
            RID="$2"
            shift 2
            ;;
        --dmg)
            BUILD_DMG=true
            shift
            ;;
        --install)
            INSTALL_APP=true
            shift
            ;;
        --out)
            OUT_DIR="$2"
            shift 2
            ;;
        -h|--help)
            echo "Usage: $0 [--rid osx-arm64|osx-x64] [--dmg] [--install] [--out <dir>]"
            exit 0
            ;;
        *)
            echo "Unknown option: $1" >&2
            exit 1
            ;;
    esac
done

PROJECT="${REPO_ROOT}/src/Meshwork.Client.Avalonia.Desktop/Meshwork.Client.Avalonia.Desktop.csproj"
PUBLISH_DIR="${OUT_DIR}/publish-${RID}"
APP_BUNDLE="${OUT_DIR}/Meshwork.app"

echo "==> Publishing Meshwork Desktop (${RID})..."
rm -rf "${PUBLISH_DIR}" "${APP_BUNDLE}"
mkdir -p "${OUT_DIR}"

dotnet publish "${PROJECT}" \
    -c Release \
    -r "${RID}" \
    --self-contained true \
    -p:PublishSingleFile=false \
    -p:DebugType=none \
    -p:DebugSymbols=false \
    -o "${PUBLISH_DIR}"

echo "==> Assembling ${APP_BUNDLE}..."
mkdir -p "${APP_BUNDLE}/Contents/MacOS" "${APP_BUNDLE}/Contents/Resources"
cp -R "${PUBLISH_DIR}/." "${APP_BUNDLE}/Contents/MacOS/"
cp "${SCRIPT_DIR}/Info.plist" "${APP_BUNDLE}/Contents/Info.plist"
cp "${SCRIPT_DIR}/Meshwork.icns" "${APP_BUNDLE}/Contents/Resources/Meshwork.icns"
chmod +x "${APP_BUNDLE}/Contents/MacOS/Meshwork.Client.Avalonia.Desktop"

# Clean up intermediate publish folder
rm -rf "${PUBLISH_DIR}"

echo "==> Ad-hoc code signing ${APP_BUNDLE}..."
codesign --force --deep --sign - "${APP_BUNDLE}"
codesign --verify --deep --strict "${APP_BUNDLE}"

echo "==> Built: ${APP_BUNDLE}"

if [[ "${BUILD_DMG}" == "true" ]]; then
    DMG_STAGE="${OUT_DIR}/dmg-stage-${RID}"
    DMG_PATH="${OUT_DIR}/Meshwork-${RID}.dmg"
    rm -rf "${DMG_STAGE}" "${DMG_PATH}"
    mkdir -p "${DMG_STAGE}"
    cp -R "${APP_BUNDLE}" "${DMG_STAGE}/"
    ln -s /Applications "${DMG_STAGE}/Applications"

    echo "==> Creating DMG: ${DMG_PATH}..."
    hdiutil create \
        -volname "Meshwork" \
        -srcfolder "${DMG_STAGE}" \
        -ov -format UDZO \
        "${DMG_PATH}"
    rm -rf "${DMG_STAGE}"
    echo "==> Built DMG: ${DMG_PATH}"
fi

if [[ "${INSTALL_APP}" == "true" ]]; then
    echo "==> Installing to /Applications/Meshwork.app..."
    rm -rf "/Applications/Meshwork.app"
    cp -R "${APP_BUNDLE}" "/Applications/Meshwork.app"
    echo "==> Installed: /Applications/Meshwork.app"
fi
