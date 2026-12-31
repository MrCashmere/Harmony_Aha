#!/usr/bin/env python3
"""An isolated iproute2 test double. Never invokes the system ip command."""
import json
import os
from pathlib import Path
import sys

base = Path(__file__).parent
path = base / "state"
state = json.loads(path.read_text()) if path.exists() else {}
args = " ".join(sys.argv[1:])
fault = os.getenv("LAB_FAULT")
with (base / "commands").open("a") as log:
    print(args, file=log)
uid = 10155
go = "192.168.49.1"
dev = "p2p-wlan0-0"
peer = "192.168.49.44"
route = f"192.168.49.0/24 dev {dev} scope link src {go}"
default = f"default via {peer} dev {dev} src {go}"
rule = f"priority 17557 from {go}/32 uidrange {uid}-{uid} lookup 63537"
if args == f"-o link show dev {dev}":
    mac = "02:00:00:00:00:00" if fault == "redacted" else "82:11:22:33:44:55"
    index = 12 if fault == "reused" and state.get("rule") else 11
    print(f"{index}: {dev}: <UP,LOWER_UP> mtu 1500 qdisc noqueue state UP group default qlen 1000\\    link/ether {mac} brd ff:ff:ff:ff:ff:ff")
elif args == f"-4 -o address show dev {dev} scope global":
    print(f"11: {dev}    inet {go}/24 brd 192.168.49.255 scope global {dev}\\       valid_lft forever preferred_lft forever")
    if fault == "two":
        print("11: another address")
elif args == "-4 rule show":
    print("0:\tfrom all lookup local")
    print("32000:\tfrom all unreachable")
    if fault == "priority":
        print("17557:\tfrom all lookup 90")
    if fault == "lookup":
        print("13000:\tfrom all lookup 63537")
    if state.get("rule"):
        end = uid * 10 if fault == "widened" else uid
        print(f"17557:\tfrom {go} uidrange {uid}-{end} lookup 63537 ")
        if fault == "duplicate":
            print("17557:\tfrom all lookup main")
elif args == "-4 route show table all":
    print("default via 10.0.2.2 dev wlan0 table wlan0 proto static")
    if fault == "occupied":
        print("192.0.2.0/24 dev dummy0 table 63537 proto static")
elif args == "-4 route show table 63537":
    if fault == "named":
        print("172.19.0.0/16 dev dummy0")
    if state.get("default"):
        print(default + " mtu 1280")
    if state.get("link") and fault != "lost-link":
        print(route)
elif args == f"-4 route get 198.51.100.9 from {go} oif {dev} uid {uid}":
    if fault == "policy" or not state.get("default"):
        print(f"198.51.100.9 from {go} via 10.0.2.2 dev wlan0 table wlan0 uid {uid}")
    else:
        print(f"198.51.100.9 from {go} via {peer} dev {dev} table 63537 uid {uid}")
elif args == f"-4 neigh show to {peer} dev {dev}":
    print(f"{peer} FAILED" if fault == "neighbor" else f"{peer} lladdr 02:42:03:14:85:18 REACHABLE")
else:
    allowed = {}
    for operation in ("add", "del"):
        allowed[f"-4 route {operation} table 63537 {route}"] = "link"
        allowed[f"-4 route {operation} table 63537 {default}" + (" mtu 1280" if operation == "add" else "")] = "default"
        allowed[f"-4 rule {operation} {rule}"] = "rule"
    if args not in allowed:
        (base / "invalid").write_text(args)
        raise SystemExit(2)
    label = allowed[args]
    if " add " in args:
        if label == fault or state.get(label):
            raise SystemExit(2)
        state[label] = True
    elif state.pop(label, None) is not True:
        (base / "invalid").write_text("unowned release " + args)
        raise SystemExit(2)
    path.write_text(json.dumps(state))
