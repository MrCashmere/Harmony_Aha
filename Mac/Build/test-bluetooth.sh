#!/bin/bash
# Exercise production ARC code with a deterministic queue and mock IOBluetooth.
set -euo pipefail
cd "$(dirname "$0")/../NativeTests"
temp=$(mktemp -d "${TMPDIR:-/tmp}/commshare-radio.XXXXXXXX")
trap 'rm -rf "$temp"' EXIT
# Place the original translation unit beside no headers. Only the framework
# imports in CommShare.h resolve to test doubles, never to a live radio.
cp ../Native/Bluetooth.m "$temp/Bluetooth.m"
common=(-Wall -Werror -fPIC -fblocks -fobjc-exceptions -fexceptions -I"$PWD")
sources=("$temp/Bluetooth.m" InquiryTests.m)
native=(-O2)
if [[ "${CS_SANITIZE:-0}" == 1 ]]; then
    native+=(-fsanitize=address,undefined -fno-omit-frame-pointer -g)
fi
if [[ "$(uname -s)" == Darwin ]]; then
    compiler=(xcrun clang)
    link=(-framework Foundation)
    shared=-dynamiclib
else
    : "${CS_OBJC_ROOT:?Set CS_OBJC_ROOT to an installed libobjc2 prefix}"
    compiler=("${CLANG:-clang}")
    common+=(-fobjc-runtime=gnustep-2.0 -I"$CS_OBJC_ROOT/include")
    "${compiler[@]}" "${common[@]}" -O2 -fno-objc-arc -c TestRoot.m -o "$temp/root.o"
    sources+=(TestFoundation.m "$temp/root.o")
    link=(-L"$CS_OBJC_ROOT/lib" -Wl,-rpath,"$CS_OBJC_ROOT/lib" -lobjc -lpthread)
    shared=-shared
fi
"${compiler[@]}" "${common[@]}" "${native[@]}" -fobjc-arc "${sources[@]}" "${link[@]}" -o "$temp/inquiry"
"$temp/inquiry"
if [[ -n "${1:-}" ]]; then
    # Keep sanitizer runtimes out of the managed host process.
    "${compiler[@]}" "${common[@]}" -O2 -fobjc-arc -DCS_MANAGED_TEST "$shared" "${sources[@]}" "${link[@]}" -o "$temp/fixture"
    CS_TEST_BRIDGE="$temp/fixture" dotnet "$1" NativeRadio
fi
