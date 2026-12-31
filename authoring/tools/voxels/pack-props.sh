#!/usr/bin/env bash
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/../../.." && pwd)"
VERSION="$(sed -n 's/.*<RustyEnginePackageVersion>\(.*\)<\/RustyEnginePackageVersion>.*/\1/p' "$ROOT/Directory.Build.props" | head -n 1)"
RUSTY_BIN="$HOME/.cache/rusty-engine/pairs/$VERSION/runtime-pack/bin/rusty"
if [[ ! -x "$RUSTY_BIN" ]]; then
  echo "Pinned rusty binary not found at $RUSTY_BIN; run 'rusty install' first." >&2
  exit 1
fi
mkdir -p "$ROOT/content/levels/voxels/objects"
"$RUSTY_BIN" asset cube-objects \
  "$ROOT/authoring/tools/voxels/stoneroad-props.json" \
  --output "$ROOT/content/levels/voxels/objects"
