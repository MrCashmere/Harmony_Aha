#!/usr/bin/env bash
# Optional emulator-only synthetic peer and independent Android client.
# All files stay in .work. No ADB, device installation, or package uploads.
set -euo pipefail
umask 077
cd "$(dirname "$0")/.."
: "${ANDROID_NDK_HOME:?NDK r28c}"
: "${JAVA_HOME:?JDK 21}"
: "${ANDROID_HOME:?Android SDK}"
export PATH="$JAVA_HOME/bin:$PATH"
out=.work/path
bt="$ANDROID_HOME/build-tools/36.0.0"
android="$ANDROID_HOME/platforms/android-36/android.jar"
mkdir -p "$out"/{classes,dex} .work/sign
(
    export GOOS=android GOARCH=amd64 CGO_ENABLED=1
    export CC="$ANDROID_NDK_HOME/toolchains/llvm/prebuilt/linux-x86_64/bin/x86_64-linux-android29-clang"
    go build -trimpath -buildvcs=false -ldflags="-s -w -extldflags=-Wl,-z,max-page-size=16384" \
       -o "$out/isolated-peer" Tests/path/phone.go
)
javac --release 17 -encoding UTF-8 -cp "$android" -d "$out/classes" Tests/path/Client.java
"$bt/d8" --release --min-api 29 --lib "$android" --output "$out/dex" "$out/classes/dev/commshare/pathclient/Client.class"
"$bt/aapt2" link -I "$android" --manifest Tests/path/AndroidManifest.xml -o "$out/base.apk"
python3 - <<'PY'
from zipfile import ZipFile, ZIP_DEFLATED
with ZipFile(".work/path/base.apk","a") as apk:
    apk.write(".work/path/dex/classes.dex", "classes.dex", compress_type=ZIP_DEFLATED)
PY
"$bt/zipalign" -f 4 "$out/base.apk" "$out/aligned.apk"
key=.work/sign/test-only.p12
pw=.work/sign/test-only-password
if [[ ! -f "$key" ]]; then
    openssl rand -hex 32 > "$pw"
    keytool -genkeypair -storetype PKCS12 -keystore "$key" -alias client \
        -dname 'CN=Isolated Emulator Test Only' -keyalg RSA -keysize 2048 \
        -validity 365 -storepass:file "$pw" -noprompt
fi
"$bt/apksigner" sign --ks "$key" --ks-pass "file:$pw" --ks-key-alias client \
   --v4-signing-enabled false --out "$out/PathClient.apk" "$out/aligned.apk"
"$bt/apksigner" verify "$out/PathClient.apk"
echo "Test only: $out/PathClient.apk and $out/isolated-peer"
