#!/usr/bin/env bash
# Rebuild the Claude Code status line (NativeAOT), swap the fresh binary into the path Claude Code
# actually runs (bin/statusline[.exe]), and push the source to the public gist. Run after editing
# Program.cs — one command keeps the live status line AND the gist in sync.
#
#   ./update.sh              build + deploy + push gist   (default)
#   ./update.sh --no-gist    build + deploy only
#   ./update.sh --gist-only  push gist only (no rebuild)
#
# The gist (https://gist.github.com/sebgod/<GIST_ID>) mirrors three files: Statusline.cs (this dir's
# Program.cs), statusline.csproj, and this update.sh, so it's a complete, buildable snapshot.
set -euo pipefail

GIST_ID=62ad7e9aae0f93d4da19638cac3cf46a
cd "$(dirname "${BASH_SOURCE[0]}")"   # always operate from the statusline dir

build=1; gist=1
case "${1:-}" in
  --no-gist)   gist=0 ;;
  --gist-only) build=0 ;;
  "")          ;;
  *) echo "usage: ${0##*/} [--no-gist | --gist-only]" >&2; exit 2 ;;
esac

if [ "$build" = 1 ]; then
  # NativeAOT links with MSVC link.exe, which the SDK locates via vswhere. vswhere lives in the
  # VS Installer dir, which is not on PATH under git bash -- without it the link step dies with
  # "'vswhere.exe' is not recognized". Harmless no-op where the dir is absent.
  vsi="/c/Program Files (x86)/Microsoft Visual Studio/Installer"
  if [ -d "$vsi" ]; then PATH="$vsi:$PATH"; fi   # plain && would trip `set -e` when absent
  echo "> dotnet publish (NativeAOT)..."
  dotnet publish -c Release >/dev/null
  case "$(uname -s)" in MINGW*|MSYS*|CYGWIN*) exe_name=statusline.exe ;; *) exe_name=statusline ;; esac
  exe="$(ls -1 bin/Release/*/*/publish/$exe_name 2>/dev/null | head -1)"
  [ -n "$exe" ] || { echo "  x published $exe_name not found under bin/Release/*/*/publish/" >&2; exit 1; }
  # The live exe is invoked on every prompt repaint (tens of ms), so it can be briefly file-locked.
  # Retry the swap over a few seconds to land in a gap between invocations.
  echo "> swapping bin/$exe_name..."
  ok=0
  for i in $(seq 1 30); do
    if cp -f "$exe" "bin/$exe_name.new" 2>/dev/null && mv -f "bin/$exe_name.new" "bin/$exe_name" 2>/dev/null; then ok=1; echo "  ok: swapped on attempt $i"; break; fi
    sleep 0.2
  done
  [ "$ok" = 1 ] || { echo "  x could not overwrite bin/$exe_name (still locked after retries)" >&2; exit 1; }
fi

if [ "$gist" = 1 ]; then
  echo "> pushing source -> gist $GIST_ID ..."
  trap 'rm -f .gist-body.json' EXIT
  # Read by RELATIVE path (cwd is this dir) so native python doesn't choke on MSYS /c/... paths.
  # json.dumps() is ASCII-escaped by default, so the primes/arrows in the source survive any stdout
  # encoding. Gist file names: Program.cs -> Statusline.cs (the name the gist has always used).
  py=$(command -v python3 || command -v python)
  "$py" -c "import json; open('.gist-body.json','w',encoding='utf-8').write(json.dumps({'files':{'Statusline.cs':{'content':open('Program.cs',encoding='utf-8').read()},'statusline.csproj':{'content':open('statusline.csproj',encoding='utf-8').read()},'update.sh':{'content':open('update.sh',encoding='utf-8').read()}}}))"
  gh api "gists/$GIST_ID" -X PATCH --input .gist-body.json --jq '"  ok: " + .html_url'
fi

echo "done."
