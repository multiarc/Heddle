#!/usr/bin/env bash
# Only packages staged by this build may satisfy the manifest and RID install.
set -euo pipefail
feed=$(cd "${1:?package directory required}" && pwd)
expected=${2:?expected version required}
isolated=$(mktemp -d)
trap 'rm -rf "$isolated"' EXIT
export NUGET_PACKAGES="$isolated/packages"
dotnet tool install Heddle.LanguageServer --tool-path "$isolated/bin" \
  --source "$feed" --version "$expected" --no-http-cache
tool="$isolated/bin/heddle-lsp"
if [[ -f "$tool.cmd" ]]; then tool+=.cmd; fi
actual=$("$tool" --version)
actual=${actual%$'\r'}
if [[ "$actual" != "$expected" ]]; then
  echo "Expected heddle-lsp $expected but installed $actual" >&2
  exit 1
fi
echo "Verified staged heddle-lsp $actual"
