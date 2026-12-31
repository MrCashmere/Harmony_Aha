#!/usr/bin/env bash
set -euo pipefail
umask 077
cd "$(dirname "$0")/.."
: "${ANDROID_HOME:?Android SDK root required}"
bt="$ANDROID_HOME/build-tools/36.0.0"
input=App/bin/Release/net10.0-android36.0/dev.commshare.receiver.apk
out=out/CommShare-Receiver-0.1.0-lab.apk
mkdir -p .work/sign out
key=.work/sign/lab.p12
pw=.work/sign/password
if [[ ! -f "$key" ]]; then
  openssl rand -hex 32 > "$pw"
  keytool -genkeypair -storetype PKCS12 -keystore "$key" -alias receiver \
    -dname 'CN=CommShare Receiver Local Research Build' -keyalg RSA -keysize 3072 \
    -validity 3650 -storepass:file "$pw" -noprompt
fi
"$bt/zipalign" -f -P 16 4 "$input" .work/aligned.apk
"$bt/apksigner" sign --ks "$key" --ks-pass "file:$pw" --ks-key-alias receiver \
  --v4-signing-enabled false --out "$out" .work/aligned.apk
"$bt/apksigner" verify --verbose --print-certs "$out"
"$bt/zipalign" -c -P 16 4 "$out"
"$bt/aapt" dump badging "$out" | grep -E '^(package:|sdkVersion:|targetSdkVersion:|launchable-activity:|native-code:)'
