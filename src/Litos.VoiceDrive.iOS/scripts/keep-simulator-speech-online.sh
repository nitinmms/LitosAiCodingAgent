#!/bin/bash
# Simulator only. iOS sends speech recognition to the on-device recogniser whenever it thinks the language model is
# installed, but the Simulator's en-IN model is a placeholder (AssetData holds only "Restore"; mini.json is missing),
# so every listen fails with "Failed to initialize recognizer". With the placeholder out of the way, iOS uses Apple's
# servers, which work. The Simulator's asset updates put the placeholder back every so often (2026-12-17: about an
# hour later), so this keeps moving it aside while you test. Ctrl-C to stop. See docs/ReadMe_VoiceDriveConversation.md §5.7.
#
# Usage: scripts/keep-simulator-speech-online.sh [simulator-udid]   (default: the booted simulator)
set -euo pipefail

udid="${1:-$(xcrun simctl list devices booted | grep -Eo '[0-9A-F-]{36}' | head -1)}"
[ -n "$udid" ] || { echo "No booted simulator; pass its UDID." >&2; exit 1; }
assets="$HOME/Library/Developer/CoreSimulator/Devices/$udid/data/private/var/MobileAsset/AssetsV2/com_apple_MobileAsset_UAF_Siri_Understanding/purpose_auto"
echo "Watching $assets"

while true; do
    for asset in "$assets"/*.asset; do
        [ -d "$asset/AssetData" ] || continue
        # A placeholder: AssetData holds nothing but "Restore". Real models (and the other small assets) are left alone.
        if [ "$(ls "$asset/AssetData")" = "Restore" ]; then
            target="$asset.placeholder-$(date +%H%M%S)"
            mv "$asset" "$target"
            pkill -f localspeechrecognition 2>/dev/null || true
            echo "$(date '+%H:%M:%S') moved a placeholder speech model aside: $(basename "$target")"
        fi
    done
    sleep 5
done
