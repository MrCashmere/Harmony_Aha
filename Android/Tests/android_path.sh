#!/system/bin/sh
# Optional TWO-APP data path check, on a clean disposable AOSP debug AVD only.
# The test-only client sends a fixed nonsecret pattern to a TEST-NET host.
# It requires a VPN scoped to just its own UID and the single /32 target.
set -efu
export PATH=/system/bin:/system/xbin
umask 077
[ "$(getprop ro.kernel.qemu)" = 1 ] || [ "$(getprop ro.boot.qemu)" = 1 ] || exit 2
[ "$(id -u)" = 0 ] && [ "$(getenforce)" = Enforcing ] || exit 2
case "$(getprop ro.hardware)" in ranchu|goldfish) ;; *) exit 2 ;; esac
tmp=/data/local/tmp
mod=$tmp/csr-module
dev=p2plab0
other=p2plab1
go=192.168.251.1
gateway=192.168.251.2
pkg=dev.commshare.devicelab
client=dev.commshare.pathclient
[ -x "$tmp/isolated-peer" ] && [ -f "$mod/lease.sh" ] || exit 2
uid=$(cmd package list packages -U --user 0 "$pkg" | sed -n 's/^package:dev\.commshare\.devicelab uid:\([0-9]*\)$/\1/p')
cid=$(cmd package list packages -U --user 0 "$client" | sed -n 's/^package:dev\.commshare\.pathclient uid:\([0-9]*\)$/\1/p')
[ -n "$uid" ] && [ -n "$cid" ] && [ "$uid" != "$cid" ] || exit 2
if ip -4 rule show | grep -Eq '^17557:|lookup 63537([[:space:]]|$)'; then exit 2; fi
[ -z "$(ip -4 route show table 63537 2>/dev/null)" ] || exit 2
if ip -o link show | grep -Eq ' (tun[0-9]+|p2plab[01])[:@]'; then exit 2; fi
if ip -4 route show table all | grep -Eq '(^| )192\.168\.251\.|(^| )198\.51\.100\.'; then exit 2; fi
lab=$(mktemp -d "$tmp/csrcheck.XXXXXXXX")
have_link=0
helper=
child=
cleanup() {
    trap - EXIT HUP INT TERM
    if [ -n "$helper" ]; then
        print -p -r -- END 2>/dev/null || :
        wait "$helper" || :
    fi
    if [ -n "$child" ]; then
        : > "$lab/stop"
        wait "$child" || :
    fi
    if [ "$have_link" = 1 ] && ip link show dev "$dev" >/dev/null 2>&1; then ip link del "$dev" || :; fi
    if [ -f "$lab/peer" ]; then cat "$lab/peer"; fi
    # All names below are private files created by this test run.
    rm -f "$lab/stop" "$lab/peer" "$lab/ns" "$lab/module.prop" "$lab/lease.sh"
    rmdir "$lab"
}
trap 'cleanup' EXIT
trap 'exit 1' HUP INT TERM
# The receiver's release module stays unmodified. In a separate temporary
# fixture change exactly the identity of the VPN owner to the DeviceLab UID.
sed 's/^PKG=dev\.commshare\.receiver$/PKG=dev.commshare.devicelab/' "$mod/lease.sh" > "$lab/lease.sh"
grep -Fxq "PKG=$pkg" "$lab/lease.sh"
cp "$mod/module.prop" "$lab/module.prop"
ip link add "$dev" type veth peer name "$other"
have_link=1
# The new namespace has neither a physical interface nor a default route.
# It owns both the simulated next hop and the terminal TEST-NET address.
unshare -n /system/bin/sh -c '
    set -efu
    lab=$1
    [ -z "$(ip -4 -o addr show scope global)" ] || exit 2
    echo $$ > "$lab/ns"
    n=0
    while ! ip link show dev p2plab1 >/dev/null 2>&1; do
        [ ! -e "$lab/stop" ] && [ "$n" -lt 40 ] || exit 2
        n=$((n+1))
        sleep 0.5
    done
    ip link set p2plab1 address 02:22:33:44:55:66
    ip link set p2plab1 up
    ip addr add 192.168.251.2/24 dev p2plab1
    ip link set lo up
    ip addr add 198.51.100.18/32 dev lo
    [ -z "$(ip -4 route show default)" ] || exit 2
    /data/local/tmp/isolated-peer isolated-emulator-peer &
    peer=$!
    n=0
    while [ ! -e "$lab/stop" ] && [ "$n" -lt 320 ]; do
        n=$((n+1))
        sleep 1
    done
    if kill -0 "$peer" 2>/dev/null; then kill "$peer" 2>/dev/null || :; fi
    wait "$peer" || :
' path-peer "$lab" >"$lab/peer" 2>&1 &
child=$!
n=0
while [ ! -s "$lab/ns" ]; do
    n=$((n+1)); [ "$n" -lt 40 ] || exit 1
    sleep 0.5
done
ns=$(cat "$lab/ns")
[ "$ns" = "$child" ] || exit 2
ip link set "$other" netns "$ns"
ip link set dev "$dev" address 82:11:22:33:44:55
ip link set dev "$dev" up
ip -4 addr add "$go/24" dev "$dev"
n=0
until grep -qx 'READY peer' "$lab/peer"; do
    n=$((n+1)); [ "$n" -lt 45 ] || exit 1
    sleep 0.5
done
ip -4 neigh add "$gateway" lladdr 02:22:33:44:55:66 nud reachable dev "$dev"
receive() {
    IFS= read -r -p -t 32 line || { echo 'No lease response'; exit 1; }
    case "$line" in "$1"*) ;; *) echo "Unexpected reply $line"; exit 1 ;; esac
}
echo "Isolated peer ready; VPN and client UIDs are different"
/system/bin/sh "$lab/lease.sh" |&
helper=$!
receive 'READY 1'
print -p -r -- "LINK $uid $dev $go"
receive 'LINK '
set -- $line
index=$2
print -p -r -- "VIA $gateway"
receive ROUTED
echo "ROUTED test-only link"
am start -n "$pkg/.MainActivity" --ei lab_index "$index"
echo 'Tap the isolated-path button and confirm the scoped VPN on the emulator.'
client_started=0
n=0
while [ "$n" -lt 190 ]; do
    n=$((n+1))
    print -p -r -- PING
    receive OK
    if grep -q '^FAIL' "$lab/peer"; then exit 1; fi
    if ip -4 -o address show | grep -Eq ' tun[0-9]+ +inet 192\.0\.2\.2/32 '; then
        if [ "$client_started" = 0 ]; then
            sleep 2
            am start -n "$client/.Client"
            client_started=1
        fi
    elif [ "$client_started" = 1 ]; then
        echo 'VPN removed'
        break
    fi
    sleep 1
done
[ "$client_started" = 1 ] || exit 1
print -p -r -- END
receive DONE
wait "$helper"
helper=
grep -q '^PASS peer TCP and UDP from GO source' "$lab/peer" || exit 1
if ip -4 rule show | grep -q '^17557:'; then exit 1; fi
[ -z "$(ip -4 route show table 63537 2>/dev/null)" ] || exit 1
cleanup
if ip -o link show | grep -Eq ' (tun[0-9]+|p2plab[01])[:@]'; then exit 1; fi
echo 'PASS peer path and teardown. Also check the separate CommSharePath client log.'
