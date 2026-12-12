#!/usr/bin/env bash
# Put a fresh status line exe where Claude Code actually runs it (bin/statusline.exe).
#
#   ./update.sh            build it here (NativeAOT) from this checkout. Run after editing Statusline.cs, then
#                          commit and push as usual. Needs the .NET SDK and MSVC.
#   ./update.sh --release  install the latest GitHub release's exe for this machine's architecture instead,
#                          checked against the release's SHA256SUMS. Needs only curl, so a machine without the
#                          SDK keeps up too.
#
# (Until 2026-12-12 this also pushed the source to a gist; the repo replaced the gist.)
set -euo pipefail

cd "$(dirname "${BASH_SOURCE[0]}")"   # always operate from the repo root

usage() { echo "usage: ${0##*/} [--release]" >&2; exit 2; }
[ $# -le 1 ] || usage
mode=build
case "${1-}" in
  "") ;;
  --release) mode=release ;;
  *) usage ;;
esac

# The live exe is invoked on every prompt repaint (tens of ms), so it can be briefly file-locked.
# Retry the swap over a few seconds to land in a gap between invocations.
swap() {
  echo "> swapping bin/statusline.exe..."
  mkdir -p bin
  local i
  for i in $(seq 1 30); do
    if cp -f "$1" bin/statusline.exe 2>/dev/null; then echo "  ok: swapped on attempt $i"; return 0; fi
    sleep 0.2
  done
  echo "  x could not overwrite bin/statusline.exe (still locked after retries)" >&2
  return 1
}

if [ "$mode" = release ]; then
  repo=sebgod/claude-statusline
  # The machine's own architecture, from the registry: on an arm64 machine Git Bash may itself be an emulated x64
  # process, and then uname and $PROCESSOR_ARCHITECTURE say x64. (//v, because Git Bash turns /v into a path.)
  arch=$(reg query 'HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Environment' //v PROCESSOR_ARCHITECTURE 2>/dev/null \
    | awk '/PROCESSOR_ARCHITECTURE/ {print $NF}')
  case "$arch" in
    AMD64) rid=win-x64 ;;
    ARM64) rid=win-arm64 ;;
    *) echo "  x no release exe for this machine's architecture (${arch:-unknown})" >&2; exit 1 ;;
  esac
  # releases/latest redirects to the latest release's tag page; with no release it lands elsewhere.
  tag=$(curl -fsSLI -o /dev/null -w '%{url_effective}' "https://github.com/$repo/releases/latest")
  tag=${tag##*/}
  case "$tag" in
    v*) ;;
    *) echo "  x $repo has no release to install" >&2; exit 1 ;;
  esac
  tmp=$(mktemp -d)
  trap 'rm -rf "$tmp"' EXIT
  asset="statusline-$rid.exe"
  echo "> downloading $asset from $tag..."
  curl -fsSL -o "$tmp/$asset" "https://github.com/$repo/releases/download/$tag/$asset"
  curl -fsSL -o "$tmp/SHA256SUMS" "https://github.com/$repo/releases/download/$tag/SHA256SUMS"
  if ! (cd "$tmp" && grep " $asset\$" SHA256SUMS | sha256sum -c --status -); then
    echo "  x $asset does not match the release's SHA256SUMS; nothing swapped" >&2
    exit 1
  fi
  echo "  ok: matches SHA256SUMS"
  if [ -f bin/statusline.exe ] && cmp -s "$tmp/$asset" bin/statusline.exe; then
    echo "done: bin/statusline.exe is already $tag ($rid)."
    exit 0
  fi
  swap "$tmp/$asset"
  echo "done: $tag ($rid)."
  exit 0
fi

# NativeAOT links with MSVC link.exe, which the SDK locates via vswhere. vswhere lives in the
# VS Installer dir, which is not on PATH under git bash: without it the link step dies with
# "'vswhere.exe' is not recognized". Harmless no-op where the dir is absent.
vsi="/c/Program Files (x86)/Microsoft Visual Studio/Installer"
if [ -d "$vsi" ]; then PATH="$vsi:$PATH"; fi   # plain && would trip `set -e` when absent
echo "> dotnet publish (NativeAOT)..."
dotnet publish -c Release >/dev/null
exe="$(ls -1 bin/Release/*/*/publish/statusline.exe 2>/dev/null | head -1)"
[ -n "$exe" ] || { echo "  x published exe not found under bin/Release/*/*/publish/" >&2; exit 1; }
swap "$exe"

echo "done."
