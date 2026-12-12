#!/usr/bin/env bash
# Rebuild the Claude Code status line (NativeAOT) and swap the fresh binary into the path Claude Code
# actually runs (bin/statusline.exe). Run after editing Statusline.cs, then commit and push as usual.
# (Until 2026-12-12 this also pushed the source to a gist; the repo replaced the gist.)
set -euo pipefail

cd "$(dirname "${BASH_SOURCE[0]}")"   # always operate from the repo root

[ $# -eq 0 ] || { echo "usage: ${0##*/}" >&2; exit 2; }

# NativeAOT links with MSVC link.exe, which the SDK locates via vswhere. vswhere lives in the
# VS Installer dir, which is not on PATH under git bash -- without it the link step dies with
# "'vswhere.exe' is not recognized". Harmless no-op where the dir is absent.
vsi="/c/Program Files (x86)/Microsoft Visual Studio/Installer"
if [ -d "$vsi" ]; then PATH="$vsi:$PATH"; fi   # plain && would trip `set -e` when absent
echo "> dotnet publish (NativeAOT)..."
dotnet publish -c Release >/dev/null
exe="$(ls -1 bin/Release/*/*/publish/statusline.exe 2>/dev/null | head -1)"
[ -n "$exe" ] || { echo "  x published exe not found under bin/Release/*/*/publish/" >&2; exit 1; }
# The live exe is invoked on every prompt repaint (tens of ms), so it can be briefly file-locked.
# Retry the swap over a few seconds to land in a gap between invocations.
echo "> swapping bin/statusline.exe..."
ok=0
for i in $(seq 1 30); do
  if cp -f "$exe" bin/statusline.exe 2>/dev/null; then ok=1; echo "  ok: swapped on attempt $i"; break; fi
  sleep 0.2
done
[ "$ok" = 1 ] || { echo "  x could not overwrite bin/statusline.exe (still locked after retries)" >&2; exit 1; }

echo "done."
