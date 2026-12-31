#!/usr/bin/env bash
# Builds the manager ZIP, verifies the protocol and transport, then signs
# the lab APK locally. No ADB, root commands or device changes.
set -euo pipefail
umask 077
cd "$(dirname "$0")/.."
: "${ANDROID_HOME:?set ANDROID_HOME to the Android SDK}"
: "${ANDROID_NDK_HOME:?set ANDROID_NDK_HOME to NDK r28c}"
: "${JAVA_HOME:?set JAVA_HOME to a JDK 21 directory}"
export PATH="$JAVA_HOME/bin:$PATH"
export DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE=1
mkdir -p out .work/sign
config=("-p:AndroidSdkDirectory=$ANDROID_HOME" "-p:JavaSdkDirectory=$JAVA_HOME"
  "-p:AndroidDebugKeyStore=$PWD/.work/sign/debug.keystore" -m:1)
python3 tools/module.py
python3 Tests/test_module.py
python3 tools/reference.py
dotnet restore Tests/Checks.csproj --locked-mode -m:1
dotnet restore App/Receiver.csproj --locked-mode "${config[@]}"
dotnet run --project Tests/Checks.csproj --no-restore -c Release
(
  cd Forwarder
  go mod download
  go mod verify
  go vet ./...
  go test -mod=readonly -count=1 -timeout=90s -v .
)
python3 tools/notices.py
bash tools/native.sh
dotnet build App/Receiver.csproj -c Release --no-restore --no-incremental "${config[@]}"
bash tools/sign.sh
python3 tools/check_build.py
(
  cd out
  sha256sum CommShare-Receiver-0.1.0-lab.apk CommShare-Magisk-KernelSU-0.1.0-lab.zip > SHA256SUMS.txt
  sha256sum --check SHA256SUMS.txt
)
