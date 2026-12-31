#!/usr/bin/env bash
# Optional test-only APK. Does not install anything or request root.
set -euo pipefail
umask 077
cd "$(dirname "$0")/.."
: "${ANDROID_NDK_HOME:?NDK r28c}"
: "${JAVA_HOME:?JDK 21}"
: "${ANDROID_HOME:?Android SDK}"
mkdir -p .work/devicelab .work/sign
cp DeviceLab/loopback.go Forwarder/{engine,native,probe}.go Forwarder/go.mod Forwarder/go.sum .work/devicelab/
(
  cd .work/devicelab
  export GOOS=android GOARCH=amd64 CGO_ENABLED=1
  export CC="$ANDROID_NDK_HOME/toolchains/llvm/prebuilt/linux-x86_64/bin/x86_64-linux-android29-clang"
  go build -mod=readonly -trimpath -buildvcs=false -buildmode=c-shared \
    -ldflags="-s -w -extldflags=-Wl,-z,max-page-size=16384" -o libtestloop.so engine.go native.go probe.go loopback.go
)
config=("-p:AndroidSdkDirectory=$ANDROID_HOME" "-p:JavaSdkDirectory=$JAVA_HOME"
        "-p:AndroidDebugKeyStore=$PWD/.work/sign/debug.keystore" -m:1)
dotnet restore DeviceLab/DeviceLab.csproj --locked-mode "${config[@]}" "${@}"
dotnet build DeviceLab/DeviceLab.csproj -c Release --no-incremental --no-restore "${config[@]}"
echo "Test only: DeviceLab/bin/Release/net10.0-android36.0/android-x64/dev.commshare.devicelab-Signed.apk"
