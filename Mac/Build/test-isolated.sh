#!/bin/bash
# Execute only on an isolated loopback device. No privileged host changes.
set -euo pipefail
cd "$(dirname "$0")/.."
[[ "$(uname -s)" == Linux ]] || { echo 'This optional test requires Linux network namespaces.' >&2; exit 2; }
testdir="$(mktemp -d)"
trap 'rm -f -- "$testdir/public-ca.crt"; rmdir -- "$testdir"' EXIT
SSL_CERT_FILE="$testdir/public-ca.crt" unshare --user --map-root-user --net /bin/sh -ec '
    test "$(ip -o link | wc -l)" = 1
    ip link set dev lo up
    ip address add 192.168.49.2/24 dev lo
    ip address add 192.168.49.1/24 dev lo
    set -- Isolated
    if [ "${CS_SLOW_APPROVAL_TEST:-0}" = 1 ]; then set -- "$@" SlowApproval SlowSignal; fi
    if [ "${CS_SLOW_CHANNEL_TEST:-0}" = 1 ]; then set -- "$@" SlowChannel; fi
    exec dotnet Tests/bin/Release/net10.0/CommShare.Tests.dll "$@"
'
