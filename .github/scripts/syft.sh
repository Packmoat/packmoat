#!/usr/bin/env bash
# Make an SBOM with a pinned syft: the release is downloaded by version and its sha256 (from the release's checksums file) checked
# before it runs. Every argument goes to syft as it is.
# Usage: syft.sh <syft arguments...>   (Linux x86-64; a syft failure fails the step)
set -euo pipefail

version=1.57.2
sha256=ad92bd3ec1b94a3df01d4d0aec199afa9c42b72e86da436ff5f837914d32706b

dir="$(mktemp -d)"
trap 'rm -rf "$dir"' EXIT
# An optional cache folder (PACKMOAT_TOOL_CACHE) holds the release under its version and sha256. A cached file is copied into $dir and
# checked like a download; it is added to the cache only after that check, and the tool runs only from $dir.
cache="${PACKMOAT_TOOL_CACHE:-}"
cached="$cache/syft_${version}_${sha256}.tar.gz"
if [ -n "$cache" ] && [ -f "$cached" ]; then
  cp "$cached" "$dir/syft.tar.gz"
else
  curl -fsSL --retry 6 --retry-all-errors --retry-max-time 120 -o "$dir/syft.tar.gz" \
    "https://github.com/anchore/syft/releases/download/v${version}/syft_${version}_linux_amd64.tar.gz"
fi
echo "${sha256}  $dir/syft.tar.gz" | sha256sum --check --strict -
if [ -n "$cache" ] && [ ! -e "$cached" ] && [ ! -L "$cached" ]; then
  mkdir -p "$cache"
  cp "$dir/syft.tar.gz" "$cached"
fi
tar -xzf "$dir/syft.tar.gz" -C "$dir" syft
"$dir/syft" "$@"
