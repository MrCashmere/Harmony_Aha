#!/usr/bin/env python3
"""Collect license texts from the toolchain and actually linked modules."""
from pathlib import Path
import shutil
import subprocess

root = Path(__file__).resolve().parents[1]
work = root / ".work"
sdk = Path(shutil.which("dotnet")).resolve().parent
packs = list((sdk / "packs/Microsoft.Android.Runtime.Mono.36.android-arm64").glob("*/LICENSE.TXT"))
if not packs:
    raise SystemExit("Install the dotnet android workload before building")
android = max(packs, key=lambda f: tuple(int(n) for n in f.parent.name.split("."))).parent


def go(*args):
    return subprocess.check_output(["go", *args], cwd=root / "Forwarder", text=True).strip()


notices = [(name, path) for name, path in [
    ("CommShare Receiver", root / "NOTICE.md"),
    ("Aha license scope", root.parent / "LICENSING.md"),
    ("Aha license", root.parent / "LICENSE"),
    (".NET", sdk / "LICENSE.txt"),
    (".NET third-party notices", sdk / "ThirdPartyNotices.txt"),
    (".NET for Android " + android.name, android / "LICENSE.TXT"),
    (".NET for Android third-party notices", android / "THIRD-PARTY-NOTICES.TXT"),
    ("BouncyCastle.Cryptography 2.6.2", work / "reference/BouncyCastle-LICENSE.md"),
    (go("env", "GOVERSION"), Path(go("env", "GOROOT")) / "LICENSE"),
]]
template = "{{with .Module}}{{if not .Main}}{{.Path}} {{.Version}}\t{{.Dir}}{{end}}{{end}}"
for item in sorted(set(go("list", "-deps", "-mod=readonly", "-f", template, ".").splitlines())):
    if not item:
        continue
    name, base = item.split("\t")
    notices.append((name, Path(base) / "LICENSE"))
with (work / "notices.txt").open("w", encoding="utf-8", newline="\n") as f:
    for label, source in notices:
        print(f"=== {label} ===\n", source.read_text(encoding="utf-8-sig").strip(), "\n", sep="\n", file=f)
print(f"{len(notices)} notices collected")
