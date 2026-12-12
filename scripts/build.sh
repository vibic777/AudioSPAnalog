#!/usr/bin/env sh
set -eu
root=$(CDPATH='' cd -- "$(dirname -- "$0")/.." && pwd)
if [ "$#" -gt 0 ]; then
    runtime=$1
else
    case "$(uname -s)-$(uname -m)" in
        Linux-x86_64) runtime=linux-x64 ;;
        Linux-aarch64|Linux-arm64) runtime=linux-arm64 ;;
        Darwin-x86_64) runtime=osx-x64 ;;
        Darwin-arm64) runtime=osx-arm64 ;;
        *) printf '%s\n' 'Pass a runtime: win-x64, win-arm64, linux-x64, linux-arm64, osx-x64 or osx-arm64.' >&2; exit 1 ;;
    esac
fi
case "$runtime" in
    win-x64|win-arm64|linux-x64|linux-arm64|osx-x64|osx-arm64) ;;
    *) printf '%s\n' 'Unsupported runtime.' >&2; exit 1 ;;
esac
output=${2:-"$root/publish/$runtime"}
dotnet publish "$root/AudioSPAnalog.csproj" -c Release -r "$runtime" --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o "$output"
