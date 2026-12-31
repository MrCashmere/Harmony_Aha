#!/usr/bin/env python3
"""Validate the built APK, native ABIs and compiled Android manifest settings."""
from pathlib import Path
import re
import struct
import xml.etree.ElementTree as ET
import zipfile

ROOT = Path(__file__).resolve().parents[1]
OUT = ROOT / "out"
APK = OUT / "CommShare-Receiver-0.1.0-lab.apk"
MANIFEST = ROOT / "App/obj/Release/net10.0-android36.0/android/AndroidManifest.xml"
A = "{http://schemas.android.com/apk/res/android}"
ABI = {"arm64-v8a": 183, "x86_64": 62}


def manifest():
    tree = ET.parse(MANIFEST).getroot()
    assert tree.get("package") == "dev.commshare.receiver"
    assert tree.find("uses-sdk").get(A + "minSdkVersion") == "29"
    assert tree.find("uses-sdk").get(A + "targetSdkVersion") == "36"
    app = tree.find("application")
    for name in ("allowBackup", "usesCleartextTraffic"):
        assert app.get(A + name) == "false"
    assert app.get(A + "debuggable", "false") == "false"
    service, = app.findall("service")
    assert service.get(A + "permission") == "android.permission.BIND_VPN_SERVICE"
    assert service.get(A + "foregroundServiceType") == "connectedDevice"
    assert service.find("meta-data").get(A + "value") == "false"
    assert service.find("intent-filter/action").get(A + "name") == "android.net.VpnService"
    needed = {"BLUETOOTH_CONNECT", "BLUETOOTH_SCAN", "INTERNET", "NEARBY_WIFI_DEVICES",
              "FOREGROUND_SERVICE_CONNECTED_DEVICE", "ACCESS_NETWORK_STATE"}
    actual = {p.get(A + "name").split(".")[-1] for p in tree.findall("uses-permission")}
    assert needed.issubset(actual) and not actual.intersection(
        {"RECEIVE_BOOT_COMPLETED", "READ_PHONE_STATE", "READ_SMS", "MANAGE_EXTERNAL_STORAGE"})
    print("PASS · manifest, SDK, VPN service and permissions")


def callbacks():
    folder = MANIFEST.parent / "src/dev/commshare/receiver"
    for name, method in [("MainActivity", "n_onCreate:"), ("SharingService", "n_onStartCommand:"),
                         ("MainActivity_ScanReceiver", "n_onReceive:")]:
        stub = (folder / (name + ".java")).read_text()
        assert "mono.android.Runtime.register" in stub and method in stub, name
        with zipfile.ZipFile(APK) as f:
            assert method.encode() in f.read("classes.dex"), method
    print("PASS · explicit JNI callbacks in the Java stubs and APK")


def package():
    with zipfile.ZipFile(APK) as f:
        assert f.testzip() is None
        names = f.namelist()
        assert len(names) == len(set(names))
        assert not any(re.search(r"\.(exe|pfx|jks|p12|keystore|cs|sealed)$", n, re.I) for n in names)
        notices = f.read("assets/notices.txt")
        assert notices == (ROOT / ".work/notices.txt").read_bytes()
        for name in ("LICENSE", "LICENSING.md"):
            assert (ROOT.parent / name).read_text(encoding="utf-8").strip().encode() in notices
        assert {n.split("/")[1] for n in names if n.startswith("lib/")} == ABI.keys()
        for abi, machine in ABI.items():
            so = f"lib/{abi}/libcommroute.so"
            data = f.read(so)
            assert data == (ROOT / ".work" / "native" / abi / "libcommroute.so").read_bytes()
            for symbol in ("CSStart", "CSStop", "CSVerify", "CSStats", "CSCheck"):
                assert symbol.encode() + b"\0" in data
            count = 0
            for n in names:
                if not n.startswith(f"lib/{abi}/") or not n.endswith(".so"):
                    continue
                with f.open(n) as stream:
                    header = stream.read(65536)
                assert header[:6] == b"\x7fELF\x02\x01", n
                assert struct.unpack_from("<H", header, 18)[0] == machine, n
                phoff, = struct.unpack_from("<Q", header, 32)
                size, num = struct.unpack_from("<HH", header, 54)
                for i in range(num):
                    start = phoff + i * size
                    if struct.unpack_from("<I", header, start)[0] == 1:
                        alignment, = struct.unpack_from("<Q", header, start + 48)
                        assert alignment >= 16384, (n, alignment)
                        count += 1
            assert count > 0
            print(f"PASS · {abi} · {count} ELF load segments aligned for 16 KiB pages")


if __name__ == "__main__":
    manifest()
    callbacks()
    package()
