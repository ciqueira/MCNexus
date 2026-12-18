#!/bin/bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
DEFAULT_PROJECT_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"

if [ -z "${PROJECT_ROOT:-}" ]; then
    PROJECT_ROOT="$DEFAULT_PROJECT_ROOT"
fi
PROJECT_ROOT="$(cd "$PROJECT_ROOT" && pwd)"
MACOS_ROOT="${MACOS_ROOT:-$(cd "$PROJECT_ROOT/.." && pwd)}"

SCHEME="${SCHEME:-MCAppsTools}"
CONFIGURATION="${CONFIGURATION:-Release}"
APP_NAME="${APP_NAME:-MCNexus}"
VERSION_FILE="${VERSION_FILE:-$PROJECT_ROOT/MCAppsTools/VERSION}"
ENTITLEMENTS="${ENTITLEMENTS:-$PROJECT_ROOT/MCAppsTools/MCAppsTools.entitlements}"
LEX_DYLIB="${LEX_DYLIB:-$MACOS_ROOT/Lex/libLexActivator.dylib}"
PRIVATE_XCCONFIG="${PRIVATE_XCCONFIG:-$MACOS_ROOT/PrivateBuild.xcconfig}"
BUILD_ROOT="${BUILD_ROOT:-${TMPDIR:-/tmp}/MCNexus-dmg-build}"
DERIVED_DATA="$BUILD_ROOT/DerivedData"
STAGING_DIR="$BUILD_ROOT/staging"
OUTPUT_DIR="${OUTPUT_DIR:-$PROJECT_ROOT/dist}"
SWIFT_OPTIMIZATION_LEVEL="${SWIFT_OPTIMIZATION_LEVEL:--Onone}"

# Release signing & notarization defaults (explicit ALLOW_ADHOC=1 required to bypass)
ALLOW_ADHOC="${ALLOW_ADHOC:-0}"
SIGN_IDENTITY="${SIGN_IDENTITY:-Developer ID Application: Magno Dias Ciqueira (HCA362SZ43)}"
EXPECTED_TEAM_ID="${EXPECTED_TEAM_ID:-$(printf '%s' "$SIGN_IDENTITY" | sed -n 's/.*(\([A-Z0-9]\{10\}\)).*/\1/p')}"
NOTARY_PROFILE="${NOTARY_PROFILE:-mcnexus-notary}"

if [ ! -d "$PROJECT_ROOT/MCAppsTools.xcodeproj" ]; then
    echo "error: MCAppsTools project was not found at $PROJECT_ROOT/MCAppsTools.xcodeproj" >&2
    echo "Set PROJECT_ROOT to the folder that contains MCAppsTools.xcodeproj." >&2
    exit 1
fi

if [ ! -f "$VERSION_FILE" ]; then
    echo "error: VERSION file not found at $VERSION_FILE" >&2
    exit 1
fi

VERSION="$(tr -d '[:space:]' < "$VERSION_FILE" | sed 's/^v//')"
if [ -z "$VERSION" ]; then
    echo "error: VERSION file is empty" >&2
    exit 1
fi

# Configure notarization auth and fail fast before compiling
NOTARY_AUTH_ARGS=()
if [ "$ALLOW_ADHOC" != "1" ]; then
    if [ ! -f "$ENTITLEMENTS" ]; then
        echo "error: entitlements file not found at $ENTITLEMENTS" >&2
        exit 1
    fi
    plutil -lint "$ENTITLEMENTS" >/dev/null

    if ! security find-identity -v -p codesigning | grep -F "$SIGN_IDENTITY" >/dev/null 2>&1; then
        echo "error: signing identity not found in Keychain: $SIGN_IDENTITY" >&2
        echo "Install the Developer ID Application certificate or set ALLOW_ADHOC=1 for a local unsigned test build." >&2
        exit 1
    fi

    if [ -n "${NOTARY_KEY_PATH:-}" ] && [ -n "${NOTARY_KEY_ID:-}" ] && [ -n "${NOTARY_ISSUER_ID:-}" ]; then
        if [ ! -f "$NOTARY_KEY_PATH" ]; then
            echo "error: NOTARY_KEY_PATH not found at $NOTARY_KEY_PATH" >&2
            exit 1
        fi
        NOTARY_AUTH_ARGS=(--key "$NOTARY_KEY_PATH" --key-id "$NOTARY_KEY_ID" --issuer "$NOTARY_ISSUER_ID")
    else
        NOTARY_AUTH_ARGS=(--keychain-profile "$NOTARY_PROFILE")
    fi
fi

if [ ! -f "$LEX_DYLIB" ]; then
    echo "error: LexActivator dylib not found at $LEX_DYLIB" >&2
    echo "Install the Cryptlex LexActivator SDK locally or inject it from the private build repo." >&2
    exit 1
fi

LEX_ROOT="$(cd "$(dirname "$LEX_DYLIB")" && pwd)"
PROJECT_LEX_ROOT="$MACOS_ROOT/Lex"
if [ ! -e "$PROJECT_LEX_ROOT" ]; then
    ln -s "$LEX_ROOT" "$PROJECT_LEX_ROOT"
fi

if [ ! -f "$PROJECT_LEX_ROOT/LexActivator.h" ]; then
    echo "error: LexActivator header not found at $PROJECT_LEX_ROOT/LexActivator.h" >&2
    echo "The Xcode project expects the Lex SDK at $PROJECT_LEX_ROOT." >&2
    exit 1
fi

if [ ! -f "$PROJECT_LEX_ROOT/libLexActivator.dylib" ]; then
    echo "error: LexActivator dylib not found at $PROJECT_LEX_ROOT/libLexActivator.dylib" >&2
    echo "The Xcode project expects the Lex SDK at $PROJECT_LEX_ROOT." >&2
    exit 1
fi

NEXKEY_LIB="${NEXKEY_LIB:-$MACOS_ROOT/NexKey/libnexkeyruntime.a}"

if [ ! -f "$NEXKEY_LIB" ]; then
    echo "error: NexKeyRuntime static library not found at $NEXKEY_LIB" >&2
    echo "Build MCSDK for macOS (see MCSDK/docs/RELEASING.md) and point NEXKEY_LIB at its libnexkeyruntime.a, flattened alongside nexkeyruntime.h/.hpp." >&2
    exit 1
fi

NEXKEY_ROOT="$(cd "$(dirname "$NEXKEY_LIB")" && pwd)"
PROJECT_NEXKEY_ROOT="$MACOS_ROOT/NexKey"
if [ ! -e "$PROJECT_NEXKEY_ROOT" ]; then
    ln -s "$NEXKEY_ROOT" "$PROJECT_NEXKEY_ROOT"
fi

if [ ! -f "$PROJECT_NEXKEY_ROOT/nexkeyruntime.h" ]; then
    echo "error: nexkeyruntime.h not found at $PROJECT_NEXKEY_ROOT/nexkeyruntime.h" >&2
    echo "The Xcode project expects the NexKeyRuntime SDK (lib + headers, flat) at $PROJECT_NEXKEY_ROOT." >&2
    exit 1
fi

NEXCONTROL_DYLIB="${NEXCONTROL_DYLIB:-$MACOS_ROOT/NexControl/libnexcontrol_hub.dylib}"

if [ ! -f "$NEXCONTROL_DYLIB" ]; then
    echo "error: NexControl Hub dylib not found at $NEXCONTROL_DYLIB" >&2
    echo "Build MCSDK with -DMCSDK_BUILD_NEXCONTROL=ON for macOS and point NEXCONTROL_DYLIB at libnexcontrol_hub.dylib, flattened alongside nexcontrol_hub.h." >&2
    exit 1
fi

NEXCONTROL_ROOT="$(cd "$(dirname "$NEXCONTROL_DYLIB")" && pwd)"
PROJECT_NEXCONTROL_ROOT="$MACOS_ROOT/NexControl"
if [ -L "$PROJECT_NEXCONTROL_ROOT" ] && [ ! -e "$PROJECT_NEXCONTROL_ROOT" ]; then
    rm -f "$PROJECT_NEXCONTROL_ROOT"
fi
if [ ! -e "$PROJECT_NEXCONTROL_ROOT" ]; then
    ln -s "$NEXCONTROL_ROOT" "$PROJECT_NEXCONTROL_ROOT"
fi

if [ ! -f "$PROJECT_NEXCONTROL_ROOT/nexcontrol_hub.h" ]; then
    echo "error: nexcontrol_hub.h not found at $PROJECT_NEXCONTROL_ROOT/nexcontrol_hub.h" >&2
    echo "The Xcode project expects the NexControl Hub SDK (dylib + headers, flat) at $PROJECT_NEXCONTROL_ROOT." >&2
    exit 1
fi

XCODEBUILD_ARGS=(
    -project "$PROJECT_ROOT/MCAppsTools.xcodeproj"
    -scheme "$SCHEME"
    -configuration "$CONFIGURATION"
    -destination "generic/platform=macOS"
    -derivedDataPath "$DERIVED_DATA"
)
XCODEBUILD_SETTINGS=()

if [ -f "$PRIVATE_XCCONFIG" ]; then
    XCODEBUILD_ARGS+=(-xcconfig "$PRIVATE_XCCONFIG")
else
    for required_setting in DEVELOPMENT_TEAM MCNEXUS_LOCAL_BASE_URL MCNEXUS_STAGING_BASE_URL MCNEXUS_PRODUCTION_BASE_URL; do
        if [ -z "${!required_setting:-}" ]; then
            echo "error: missing required build setting $required_setting" >&2
            echo "Set it as an environment variable or create $PRIVATE_XCCONFIG locally." >&2
            exit 1
        fi
        XCODEBUILD_SETTINGS+=("$required_setting=${!required_setting}")
    done
fi

notary_submit() {
    local artifact="$1"
    local json status sub_id

    echo "Submitting $(basename "$artifact") to Apple notarization service..."
    json="$(xcrun notarytool submit "$artifact" "${NOTARY_AUTH_ARGS[@]}" --wait --output-format json)"
    status="$(printf '%s' "$json" | plutil -extract status raw - 2>/dev/null || echo "Unknown")"
    sub_id="$(printf '%s' "$json" | plutil -extract id raw - 2>/dev/null || true)"

    if [ "$status" != "Accepted" ]; then
        echo "error: notarization failed for $artifact (status=$status, id=${sub_id:-unknown})" >&2
        if [ -n "$sub_id" ]; then
            echo "--- notarytool log ($sub_id) ---" >&2
            xcrun notarytool log "$sub_id" "${NOTARY_AUTH_ARGS[@]}" >&2 || true
        fi
        exit 1
    fi
    echo "Notarization accepted ($sub_id)."
}

check_team_id() {
    local target="$1"
    local actual_team

    if [ -z "$EXPECTED_TEAM_ID" ]; then
        return 0
    fi
    actual_team="$(codesign -dv --verbose=4 "$target" 2>&1 | awk -F= '/^TeamIdentifier=/{print $2; exit}')"
    if [ "$actual_team" != "$EXPECTED_TEAM_ID" ]; then
        echo "error: TeamIdentifier mismatch on $target (expected $EXPECTED_TEAM_ID, got ${actual_team:-none})" >&2
        exit 1
    fi
}

rm -rf "$BUILD_ROOT"
mkdir -p "$STAGING_DIR" "$OUTPUT_DIR"

SRCROOT="$PROJECT_ROOT" PRIVATE_XCCONFIG="$PRIVATE_XCCONFIG" bash "$SCRIPT_DIR/sync-version.sh"

xcodebuild \
    "${XCODEBUILD_ARGS[@]}" \
    -quiet \
    CODE_SIGN_IDENTITY="-" \
    CODE_SIGN_STYLE="Manual" \
    CODE_SIGNING_ALLOWED="YES" \
    ONLY_ACTIVE_ARCH="NO" \
    ARCHS="arm64 x86_64" \
    SWIFT_OPTIMIZATION_LEVEL="$SWIFT_OPTIMIZATION_LEVEL" \
    ${XCODEBUILD_SETTINGS[@]+"${XCODEBUILD_SETTINGS[@]}"} \
    build

APP_PATH="$DERIVED_DATA/Build/Products/$CONFIGURATION/$APP_NAME.app"
if [ ! -d "$APP_PATH" ]; then
    echo "error: app not found at $APP_PATH" >&2
    exit 1
fi

STAGED_APP="$STAGING_DIR/$APP_NAME.app"
MAIN_BIN="$STAGED_APP/Contents/MacOS/$APP_NAME"

ditto "$APP_PATH" "$STAGED_APP"
xattr -cr "$STAGED_APP"
ln -s /Applications "$STAGING_DIR/Applications"

# Verify Universal architecture and required Info.plist privacy key
ARCH_INFO="$(lipo -info "$MAIN_BIN")"
case "$ARCH_INFO" in
    *"arm64"*"x86_64"*|*"x86_64"*"arm64"*) ;;
    *)
        echo "error: expected Universal binary (arm64 + x86_64), got: $ARCH_INFO" >&2
        exit 1
        ;;
esac

if ! plutil -extract NSAppleEventsUsageDescription raw "$STAGED_APP/Contents/Info.plist" >/dev/null 2>&1; then
    echo "error: NSAppleEventsUsageDescription missing from $STAGED_APP/Contents/Info.plist" >&2
    exit 1
fi

DMG_BASENAME="${APP_NAME}-${VERSION}"
FINAL_DMG="$OUTPUT_DIR/${DMG_BASENAME}.dmg"
APP_NOTARY_ZIP="$BUILD_ROOT/${DMG_BASENAME}-app-notary.zip"

if [ "$ALLOW_ADHOC" = "1" ]; then
    echo "warning: ALLOW_ADHOC=1 set; producing unsigned/ad-hoc build (NOT for release)." >&2
    codesign --force --deep --sign - "$STAGED_APP"
    codesign --verify --deep --strict --verbose=2 "$STAGED_APP"
else
    # 1) Sign nested Mach-O binaries inside-out (dylibs, helpers, plugins)
    while IFS= read -r -d '' bin; do
        if [ "$bin" = "$MAIN_BIN" ]; then
            continue
        fi
        if file -b "$bin" | grep -F "Mach-O" >/dev/null 2>&1; then
            codesign --force --options runtime --timestamp --sign "$SIGN_IDENTITY" "$bin"
            check_team_id "$bin"
        fi
    done < <(find "$STAGED_APP/Contents" -type f -print0)

    # 2) Sign main app bundle with Hardened Runtime and production entitlements
    codesign --force --options runtime --timestamp \
        --entitlements "$ENTITLEMENTS" \
        --sign "$SIGN_IDENTITY" \
        "$STAGED_APP"

    codesign --verify --deep --strict --verbose=2 "$STAGED_APP"
    check_team_id "$STAGED_APP"

    # Guard against accidental debug entitlement
    EMBEDDED_ENTITLEMENTS="$(codesign -d --entitlements - --xml "$STAGED_APP" 2>/dev/null || true)"
    case "$EMBEDDED_ENTITLEMENTS" in
        *"com.apple.security.get-task-allow"*)
            echo "error: $STAGED_APP contains com.apple.security.get-task-allow; refusing to notarize." >&2
            exit 1
            ;;
    esac

    # 3) Notarize and staple the .app BEFORE packing the DMG (offline-ready app ticket)
    rm -f "$APP_NOTARY_ZIP"
    ditto -c -k --keepParent "$STAGED_APP" "$APP_NOTARY_ZIP"
    notary_submit "$APP_NOTARY_ZIP"

    xcrun stapler staple "$STAGED_APP"
    xcrun stapler validate "$STAGED_APP"
    spctl -a -t exec -vv "$STAGED_APP"
fi

# 4) Build the DMG (retry on transient macOS hdiutil "Resource busy")
DMG_CREATED=0
for attempt in 1 2 3; do
    rm -f "$FINAL_DMG"
    if hdiutil create \
        -volname "$APP_NAME $VERSION" \
        -srcfolder "$STAGING_DIR" \
        -format UDZO \
        -imagekey zlib-level=9 \
        "$FINAL_DMG"; then
        DMG_CREATED=1
        break
    fi
    echo "warning: hdiutil create failed (attempt $attempt/3); retrying in 5s..." >&2
    sleep 5
done

if [ "$DMG_CREATED" -ne 1 ]; then
    echo "error: hdiutil could not create DMG at $FINAL_DMG" >&2
    exit 1
fi

if [ "$ALLOW_ADHOC" = "1" ]; then
    echo "Created ad-hoc DMG: $FINAL_DMG"
    exit 0
fi

# 5) Sign, notarize, staple, and validate the DMG
codesign --force --timestamp --sign "$SIGN_IDENTITY" "$FINAL_DMG"
codesign --verify --strict --verbose=2 "$FINAL_DMG"

notary_submit "$FINAL_DMG"

xcrun stapler staple "$FINAL_DMG"
xcrun stapler validate "$FINAL_DMG"
spctl -a -t open --context context:primary-signature -vv "$FINAL_DMG"

echo "Release DMG signed, notarized, stapled, and Gatekeeper-verified: $FINAL_DMG"