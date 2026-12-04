#!/usr/bin/env bash
set -euo pipefail
export DOTNET_NOLOGO=1 DOTNET_CLI_TELEMETRY_OPTOUT=1

here=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
root=$(cd -- "$here/../.." && pwd)
project="$root/avalonia/WtfNetWatch.csproj"
output=${1:-"$root/dist/linux"}

if [[ $(uname -s) != Linux || $(uname -m) != x86_64 ]]; then
    echo 'Для сборки нужен Linux x86_64.' >&2
    exit 1
fi

work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
version=$(dotnet msbuild "$project" -nologo -p:RuntimeIdentifier=linux-x64 -getProperty:Version)

dotnet publish "$project" -c Release -r linux-x64 --self-contained true \
    -p:PublishSingleFile=false -p:DebugType=none -p:DebugSymbols=false \
    -o "$work/publish"

bash "$here/package.sh" "$work/publish" "$version" "$output"
