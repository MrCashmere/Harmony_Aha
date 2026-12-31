#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/../Forwarder"
: "${ANDROID_NDK_HOME:?set ANDROID_NDK_HOME to the unpacked Android NDK r28c}"
case "$(uname -s)" in
  Linux) host=linux-x86_64 ;;
  Darwin) host=darwin-x86_64 ;;
  *) echo 'Use Linux or macOS' >&2; exit 1 ;;
esac
bin="$ANDROID_NDK_HOME/toolchains/llvm/prebuilt/$host/bin"
go mod verify
for target in 'arm64 arm64-v8a aarch64' 'amd64 x86_64 x86_64'; do
  read -r arch abi triplet <<<"$target"
  export GOOS=android GOARCH="$arch" CGO_ENABLED=1 CC="$bin/$triplet-linux-android29-clang"
  output="../.work/native/$abi"
  mkdir -p "$output"
  go build -mod=readonly -trimpath -buildvcs=false -buildmode=c-shared \
    -ldflags="-s -w -extldflags=-Wl,-z,max-page-size=16384" -o "$output/libcommroute.so" .
  "$bin/llvm-readelf" -lW "$output/libcommroute.so" | grep ' LOAD '
done
