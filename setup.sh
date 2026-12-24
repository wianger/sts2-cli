#!/bin/bash
# setup.sh — Copy the game DLLs and texts from the Steam installation, then build
#
# Prerequisites:
#   - Slay the Spire 2 installed via Steam
#   - .NET 10 SDK (ARM64 for Apple Silicon, x64 for Intel/Linux)
#
# Usage:
#   ./setup.sh                    # Auto-detect Steam path
#   ./setup.sh /path/to/game      # Manual game directory

set -eo pipefail

REPO_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# Resolve a supplied relative game directory before changing directory.
GAME_DIR="${1:-${STS2_GAME_DIR:-}}"
if [ -n "$GAME_DIR" ]; then
    GAME_DIR="$(cd "$GAME_DIR" && pwd)"
fi
cd "$REPO_DIR"

# ── Locate game directory ──


if [ -z "$GAME_DIR" ]; then
    # Auto-detect based on platform
    case "$(uname -s)" in
        Darwin)
            GAME_DIR="$HOME/Library/Application Support/Steam/steamapps/common/Slay the Spire 2/SlayTheSpire2.app/Contents/Resources/data_sts2_macos_arm64"
            if [ ! -d "$GAME_DIR" ]; then
                # Try x86_64
                GAME_DIR="$HOME/Library/Application Support/Steam/steamapps/common/Slay the Spire 2/SlayTheSpire2.app/Contents/Resources/data_sts2_macos_x86_64"
            fi
            ;;
        Linux)
            GAME_DIR="$HOME/.steam/steam/steamapps/common/Slay the Spire 2"
            if [ ! -d "$GAME_DIR" ]; then
                GAME_DIR="$HOME/.local/share/Steam/steamapps/common/Slay the Spire 2"
            fi
            # WSL: look for the Windows installation
            if [ ! -d "$GAME_DIR" ] && grep -qi microsoft /proc/version; then
                for steam in /mnt/[c-g]/{"Program Files (x86)/Steam","Program Files/Steam",SteamLibrary,Games/Steam,Steam}; do
                    if [ -d "$steam/steamapps/common/Slay the Spire 2" ]; then
                        GAME_DIR="$steam/steamapps/common/Slay the Spire 2"
                        break
                    fi
                done
            fi
            ;;
        MINGW*|MSYS*|CYGWIN*)
            GAME_DIR="C:/Program Files (x86)/Steam/steamapps/common/Slay the Spire 2"
            ;;
    esac
fi

if [ ! -d "$GAME_DIR" ]; then
    echo "❌ Game directory not found: $GAME_DIR"
    echo ""
    echo "Usage: ./setup.sh /path/to/game/data"
    echo ""
    echo "On macOS, this is usually:"
    echo "  ~/Library/Application Support/Steam/steamapps/common/Slay the Spire 2/SlayTheSpire2.app/Contents/Resources/data_sts2_macos_arm64"
    exit 1
fi

echo "📁 Game directory: $GAME_DIR"

# ── Copy DLLs ──

mkdir -p lib

echo ""
echo "📦 Copying DLLs to lib/..."
for dll in sts2 SmartFormat SmartFormat.ZString Sentry Sentry.Godot Steamworks.NET System.IO.Hashing; do
    # GAME_DIR may be the game folder or its data_sts2_* subfolder.
    src="$(find "$GAME_DIR" -name "$dll.dll" -print -quit)"
    if [ -z "$src" ]; then
        echo "❌ $dll.dll not found in $GAME_DIR"
        exit 1
    fi
    cp "$src" lib/
    echo "  ✓ $dll.dll"
done

# Refresh text alongside the engine so descriptions match the installed balance.
PCK_PATH="$(find "$GAME_DIR" "$(dirname "$GAME_DIR")" -maxdepth 2 -name '*.pck' -print -quit 2>/dev/null)"
if [ -n "$PCK_PATH" ]; then
    python3 scripts/extract_localization.py "$PCK_PATH"
else
    echo "❌ No game .pck file (the game's texts) found near $GAME_DIR"
    exit 1
fi

# ── Detect .NET SDK ──

DOTNET=""
if [ -x "$HOME/.dotnet-arm64/dotnet" ]; then
    DOTNET="$HOME/.dotnet-arm64/dotnet"
elif [ -x "$HOME/.dotnet/dotnet" ]; then
    DOTNET="$HOME/.dotnet/dotnet"
elif command -v dotnet &>/dev/null; then
    DOTNET="dotnet"
fi

if [ -z "$DOTNET" ]; then
    echo ""
    echo "❌ .NET SDK not found."
    echo "   Install .NET 10 from https://dotnet.microsoft.com/download"
    exit 1
fi

echo ""
DOTNET_VERSION=$($DOTNET --version)
# The runtime version matters too: Harmony only patches runtimes it knows.
if [ "${DOTNET_VERSION%%.*}" -lt 10 ] || ! $DOTNET --list-runtimes | grep -q "^Microsoft.NETCore.App 10\."; then
    echo "❌ .NET 10 is required (found SDK $DOTNET_VERSION)."
    echo "   Install the .NET 10 SDK from https://dotnet.microsoft.com/download"
    exit 1
fi
echo "🔧 .NET SDK: $DOTNET ($DOTNET_VERSION)"

# ── Build ──

echo ""
echo "🏗️ Building..."
if ! BUILD_LOG=$($DOTNET build src/Sts2Headless/Sts2Headless.csproj 2>&1); then
    echo "$BUILD_LOG" | grep -E "error|Error" | sort -u
    echo "❌ Build failed. A game update may have changed the engine API."
    exit 1
fi
echo "$BUILD_LOG" | tail -5

echo ""
echo "✅ Setup complete!"
echo ""
echo "To play:"
echo "  python3 python/play.py"
echo ""
echo "To run batch games:"
echo "  python3 python/play_full_run.py 10"
