#!/system/bin/sh
# Only for the optional DeviceLab hold-group check on a fresh AOSP emulator.
# No phone, default route, or VIA. Refuse to touch a pre-existing rule/table.
set -efu
export PATH=/system/bin:/system/xbin
[ "$(getprop ro.kernel.qemu)" = 1 ] || [ "$(getprop ro.boot.qemu)" = 1 ] || exit 2
[ "$(id -u)" = 0 ] && [ "$(getenforce)" = Enforcing ] || exit 2
mod=/data/local/tmp/csr-module
uid=$(cmd package list packages -U --user 0 dev.commshare.receiver | sed -n 's/^package:dev\.commshare\.receiver uid:\([0-9]*\)$/\1/p')
[ -n "$uid" ] && [ -f "$mod/lease.sh" ] || exit 2
if ip -4 rule show | grep -Eq '^17557:|lookup 63537([[:space:]]|$)'; then exit 2; fi
[ -z "$(ip -4 route show table 63537 2>/dev/null)" ] || exit 2
candidate=$(ip -4 -o address show scope global | while read -r index iface proto addr rest; do
    case "$iface" in p2p*) [ "$proto" = inet ] && echo "$iface ${addr%/*}" ;; esac
done)
set -- $candidate
[ "$#" -eq 2 ] || { echo 'Need one active p2p* group in DeviceLab'; exit 2; }
# Suppress the group MAC and address in the test report.
reply=$(printf 'LINK %s %s %s\nPING\nEND\n' "$uid" "$1" "$2" | /system/bin/sh "$mod/lease.sh") || {
    printf '%s\n' "$reply" | grep '^ERR ' || :
    exit 1
}
printf '%s\n' "$reply" | grep -q '^LINK ' || exit 1
printf '%s\n' "$reply" | grep -qx OK || exit 1
printf '%s\n' "$reply" | grep -qx DONE || exit 1
if ip -4 rule show | grep -q '^17557:'; then exit 1; fi
[ -z "$(ip -4 route show table 63537 2>/dev/null)" ] || exit 1
echo "PASS real GO link validation, scoped rule, heartbeat and rollback"
