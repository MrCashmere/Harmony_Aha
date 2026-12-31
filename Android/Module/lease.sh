#!/system/bin/sh
# Invoked only through the user's root manager. No listener, boot hook or
# files written by the APK. All input is a small line protocol on stdin.
set -f
umask 077
PATH=/system/bin:/system/xbin
export PATH
unset CDPATH ENV BASH_ENV
MODDIR=${0%/*}
[ "$MODDIR" != "$0" ] || MODDIR=.
IP=/system/bin/ip
PKG=dev.commshare.receiver
TABLE=63537
PREF=17557
own_link=0
own_rule=0
own_default=0
locked=0
dev=
peer=

clean_up() {
    trap - EXIT HUP INT TERM
    ok=1
    # Never flush a table, remove another rule by priority alone, or touch main.
    if [ "$own_rule" = 1 ]; then
        "$IP" -4 rule del priority "$PREF" from "$go/32" uidrange "$uid-$uid" lookup "$TABLE" 2>/dev/null || ok=0
    fi
    if [ "$own_default" = 1 ]; then
        "$IP" -4 route del table "$TABLE" default via "$peer" dev "$dev" src "$go" 2>/dev/null || ok=0
    fi
    if [ "$own_link" = 1 ]; then
        "$IP" -4 route del table "$TABLE" "$subnet" dev "$dev" scope link src "$go" 2>/dev/null || ok=0
    fi
    # FD 9 closes on exit, including if the process is killed.
    [ "$ok" = 1 ] || echo "ERR cleanup"
}

fail() {
    echo "ERR $1"
    exit 1
}

enabled() {
    [ -f "$MODDIR/module.prop" ] && [ ! -e "$MODDIR/disable" ] && [ ! -e "$MODDIR/remove" ]
}

decimal() {
    case "$1" in ''|*[!0-9]*|0?*) return 1 ;; esac
    [ "${#1}" -le 9 ]
}

ipv4() {
    # Sets number on success. Check every octet before shell arithmetic.
    case "$1" in ''|.*|*.|*..*|*[!0-9.]*) return 1 ;; esac
    save_ifs=$IFS
    IFS=.
    set -- $1
    IFS=$save_ifs
    [ "$#" -eq 4 ] || return 1
    number=0
    for octet in "$@"; do
        decimal "$octet" && [ "$octet" -le 255 ] || return 1
        number=$((number * 256 + octet))
    done
    return 0
}

check_uid() {
    decimal "$1" && [ "$(($1 % 100000))" -ge 10000 ] && [ "$(($1 % 100000))" -le 19999 ] || return 1
    cmd package list packages -U --user "$(($1 / 100000))" "$PKG" 2>/dev/null |
        grep -Fxq "package:$PKG uid:$1"
}

inspect() {
    link=$("$IP" -o link show dev "$dev" 2>/dev/null) || return 1
    index=${link%%:*}
    decimal "$index" && [ "$index" -gt 0 ] || return 1
    case "$link" in *"link/ether "*) ;; *) return 1 ;; esac
    mac=${link#*link/ether }
    mac=${mac%% *}
    case "$mac" in
        00:00:00:00:00:00|02:00:00:00:00:00|*[!0-9a-fA-F:]*) return 1 ;;
        ??:??:??:??:??:??) ;;
        *) return 1 ;;
    esac
    addresses=$("$IP" -4 -o address show dev "$dev" scope global 2>/dev/null) || return 1
    case "$addresses" in *'
'*) return 1 ;; esac
    case "$addresses" in *" inet $go/"*) ;; *) return 1 ;; esac
    prefix=${addresses#* inet "$go"/}
    prefix=${prefix%% *}
    decimal "$prefix" && [ "$prefix" -ge 16 ] && [ "$prefix" -le 30 ] || return 1
    current="$index $mac $prefix"
}

free_slot() {
    rules=$("$IP" -4 rule show) || return 1
    all=$("$IP" -4 route show table all) || return 1
    if printf '%s\n' "$rules" | grep -Eq "^$PREF:|[[:space:]](lookup|table)[[:space:]]+$TABLE([[:space:]]|$)"; then return 1; fi
    if printf '%s\n' "$all" | grep -Eq "[[:space:]]table[[:space:]]+$TABLE([[:space:]]|$)"; then return 1; fi
    # Also catch iproute2 configurations mapping this number to a table name.
    entries=$("$IP" -4 route show table "$TABLE" 2>/dev/null)
    [ -z "$entries" ]
}

validate_live() {
    enabled && inspect && [ "$current" = "$original" ] || fail link-lost
    active=$("$IP" -4 rule show) || fail route-lost
    # A missing or changed rule must stop the VPN promptly.
    found=$(printf '%s\n' "$active" | grep "^$PREF:") || fail route-lost
    set -- $found
    [ "$#" -eq 7 ] && [ "$1" = "$PREF:" ] && [ "$2" = from ] &&
        { [ "$3" = "$go" ] || [ "$3" = "$go/32" ]; } && [ "$4" = uidrange ] &&
        [ "$5" = "$uid-$uid" ] && [ "$6" = lookup ] && [ "$7" = "$TABLE" ] || fail route-lost
    routes=$("$IP" -4 route show table "$TABLE") || fail route-lost
    case "$routes" in *"$subnet dev $dev scope link src $go"*) ;; *) fail route-lost ;; esac
    if [ "$own_default" = 1 ]; then
        case "$routes" in *"default via $peer dev $dev src $go "*) ;; *) fail route-lost ;; esac
        # Confirm policy routing actually selects the expected next hop.
        # A route lookup uses no data. TEST-NET-2 is never contacted.
        decision=$("$IP" -4 route get 198.51.100.9 from "$go" oif "$dev" uid "$uid" 2>/dev/null) || fail policy
        case "$decision " in *" via $peer dev $dev "*) ;; *) fail policy ;; esac
    fi
}

acquire() {
    [ "$locked" = 0 ] || fail order
    uid=$1
    dev=$2
    go=$3
    check_uid "$uid" || fail uid
    case "$dev" in ''|*[!a-zA-Z0-9_.-]*|[!a-zA-Z]*|lo|eth*|rmnet*|tun*) fail interface ;; esac
    [ "${#dev}" -le 15 ] || fail interface
    ipv4 "$go" || fail address
    case "$go" in 10.*|172.1[6-9].*|172.2[0-9].*|172.3[01].*|192.168.*) ;; *) fail address ;; esac
    local_ip=$number
    inspect || fail interface
    original=$current
    mask=$(((1 << (32 - prefix)) - 1))
    base=$((local_ip & ~mask))
    [ "$local_ip" != "$base" ] && [ "$local_ip" != "$((base | mask))" ] || fail address
    subnet="$(((base >> 24) & 255)).$(((base >> 16) & 255)).$(((base >> 8) & 255)).$((base & 255))/$prefix"
    # Android mksh closes fd 9 on exec. Pass a duplicate on stdin to toybox.
    flock -n 0 <&9 || fail busy
    locked=1
    free_slot || fail conflict
    "$IP" -4 route add table "$TABLE" "$subnet" dev "$dev" scope link src "$go" || fail link-route
    own_link=1
    "$IP" -4 rule add priority "$PREF" from "$go/32" uidrange "$uid-$uid" lookup "$TABLE" || fail uid-rule
    own_rule=1
    validate_live
    echo "LINK $original"
}

activate() {
    [ "$own_rule" = 1 ] && [ "$own_default" = 0 ] || fail order
    validate_live
    peer=$1
    ipv4 "$peer" && [ "$peer" != "$go" ] && [ "$((number & ~mask))" = "$base" ] &&
        [ "$number" != "$base" ] && [ "$number" != "$((base | mask))" ] || fail peer
    # There must already be a real peer on the P2P link from the TCP handshake.
    neighbor=$("$IP" -4 neigh show to "$peer" dev "$dev" 2>/dev/null) || fail neighbor
    case "$neighbor" in *"lladdr "*" REACHABLE"*|*"lladdr "*" STALE"*|*"lladdr "*" DELAY"*|*"lladdr "*" PROBE"*) ;; *) fail neighbor ;; esac
    "$IP" -4 route add table "$TABLE" default via "$peer" dev "$dev" src "$go" mtu 1280 || fail internet-route
    own_default=1
    validate_live
    echo ROUTED
}

[ "$(id -u)" = 0 ] || fail root
enabled || fail disabled
[ -x "$IP" ] || fail ip
command -v flock >/dev/null 2>&1 || fail flock
exec 9<"$MODDIR/module.prop"
if [ "$1" = "--check" ]; then
    echo "模块已启用。此检查不修改网络。"
    if cmd package path "$PKG" 2>/dev/null | grep -q '^package:'; then echo "接收端 APK 已安装"; else echo "请安装配套 APK"; fi
    if ! flock -n 0 <&9; then echo "已有活动会话"
    elif free_slot; then echo "路由表和优先级可用"
    else echo "路由资源不可用"; fi
    exit 0
fi
trap 'clean_up' EXIT
trap 'exit 1' HUP INT TERM
echo "READY 1"
# Android /system/bin/sh (mksh) supports read -t. EOF or a lost heartbeat
# drops the lease even if the app is force-stopped.
wait_seconds=60
while IFS=' ' read -r -t "$wait_seconds" verb arg1 arg2 arg3 extra; do
    enabled || fail disabled
    [ -z "$extra" ] || fail syntax
    case "$verb" in
        LINK) acquire "$arg1" "$arg2" "$arg3"; wait_seconds=24 ;;
        VIA) [ -z "$arg2$arg3" ] || fail syntax; activate "$arg1" ;;
        PING) [ "$own_rule" = 1 ] || fail order; validate_live; echo OK ;;
        END) clean_up; echo DONE; exit 0 ;;
        *) fail syntax ;;
    esac
done
exit 0
