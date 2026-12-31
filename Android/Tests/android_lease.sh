#!/system/bin/sh
# Disposable AOSP emulator only. Requires a previously installed receiver and
# the unmodified Module/ directory pushed to /data/local/tmp/csr-module.
# All lookups use an isolated virtual link and a TEST-NET destination.
set -efu
[ "$(getprop ro.kernel.qemu)" = 1 ] || [ "$(getprop ro.boot.qemu)" = 1 ] || exit 2
[ "$(id -u)" = 0 ] || exit 2
[ "$(getenforce)" = Enforcing ] || exit 2
export PATH=/system/bin:/system/xbin
mod=/data/local/tmp/csr-module
dev=p2plab0
go=192.168.251.1
phone=192.168.251.2
uid=$(cmd package list packages -U --user 0 dev.commshare.receiver | sed -n 's/^package:dev\.commshare\.receiver uid:\([0-9]*\)$/\1/p')
[ -n "$uid" ] || { echo 'Install the test APK first'; exit 2; }
[ -f "$mod/lease.sh" ] || exit 2
# Refuse to reuse any resource. Only remove the interface if its creation succeeded.
if ip -4 rule show | grep -Eq '^17557:|lookup 63537([[:space:]]|$)'; then exit 2; fi
[ -z "$(ip -4 route show table 63537 2>/dev/null)" ] || exit 2
otherdev=p2plab1
if ip link add "$dev" type veth peer name "$otherdev"; then
    partner=1
else
    ip link add "$dev" type dummy
    partner=0
fi
trap 'ip link del "$dev"' EXIT
if [ "$partner" = 1 ]; then ip link set dev "$otherdev" up; fi
ip link set dev "$dev" address 82:11:22:33:44:55
ip link set dev "$dev" up
ip -4 address add "$go/24" dev "$dev"
ip -4 neigh add "$phone" lladdr 02:22:33:44:55:66 nud reachable dev "$dev"
ip -o link show dev "$dev"
ip -4 -o address show dev "$dev" scope global
ip -4 neigh show to "$phone" dev "$dev"
# Read acknowledgement before checking the real kernel state. Use the shell's
# coprocess pipes so no writable test file is passed to the privileged helper.
reply() {
    IFS= read -r -p -t 80 line || { echo 'no reply'; exit 1; }
    echo "$line"
    case "$line" in "$1"*) ;; *) exit 1 ;; esac
}
unset line
/system/bin/sh "$mod/lease.sh" |&
helper=$!
reply "READY 1"
print -p -r -- "LINK $uid $dev $go"
reply "LINK "
ip -4 rule show | grep '^17557:'
print -p -r -- "VIA $phone"
reply "ROUTED"
print -p -r -- PING
reply OK
ip -4 route show table 63537
match=$(ip -4 route get 198.51.100.9 from "$go" uid "$uid")
echo "$match"
case "$match" in *"via $phone dev $dev "*) ;; *) exit 1 ;; esac
other=$(ip -4 route get 198.51.100.9 from "$go" uid 2000 2>/dev/null || :)
case "$other" in *"via $phone dev $dev "*) exit 1 ;; esac
unbound=$(ip -4 route get 198.51.100.9 uid "$uid" 2>/dev/null || :)
case "$unbound" in *"via $phone dev $dev "*) exit 1 ;; esac
print -p -r -- END
reply DONE
wait "$helper"
if ip -4 rule show | grep -q '^17557:'; then exit 1; fi
[ -z "$(ip -4 route show table 63537 2>/dev/null)" ] || exit 1
ip link del "$dev"
trap - EXIT
if ip link show dev "$dev" >/dev/null 2>&1; then exit 1; fi
echo "PASS scoped route, negative lookups and rollback"
exit 0
