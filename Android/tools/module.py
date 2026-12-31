#!/usr/bin/env python3
"""Reproducible manager-only ZIP. No recovery installer or system overlay."""
from pathlib import Path
import re
import stat
import zipfile

ROOT = Path(__file__).resolve().parents[1]
MODULE = ROOT / "Module"
OUT = ROOT / "out"
LEGAL = {"LICENSE": 0o644, "LICENSING.md": 0o644}
FILES = {"module.prop": 0o644, "customize.sh": 0o755, "action.sh": 0o755,
         "lease.sh": 0o700, "skip_mount": 0o644, **LEGAL}


def content(name):
    source = (ROOT.parent if name in LEGAL else MODULE) / name
    assert source.is_file() and not source.is_symlink()
    data = source.read_bytes()
    if name in LEGAL:
        data = data.replace(b"\r\n", b"\n")
    assert b"\r" not in data and b"\x00" not in data
    return data


def package():
    prop = dict(line.split("=", 1) for line in (MODULE / "module.prop").read_text().splitlines())
    assert prop["id"] == "commshare_receiver" and int(prop["versionCode"]) > 0
    version = prop["version"]
    assert re.fullmatch(r"[0-9][A-Za-z0-9._-]*", version)
    assert version in (ROOT / "App/Receiver.csproj").read_text()
    OUT.mkdir(exist_ok=True)
    out = OUT / f"CommShare-Magisk-KernelSU-{version}.zip"
    with zipfile.ZipFile(out, "w") as z:
        for name, perms in FILES.items():
            data = content(name)
            if name.endswith(".sh"):
                assert data.startswith(b"#!/system/bin/sh\n")
            info = zipfile.ZipInfo(name, (2026, 1, 1, 0, 0, 0))
            info.create_system = 3
            info.external_attr = (stat.S_IFREG | perms) << 16
            z.writestr(info, data, compress_type=zipfile.ZIP_DEFLATED, compresslevel=9)
    with zipfile.ZipFile(out) as z:
        assert z.testzip() is None
        assert z.namelist() == list(FILES)
        for name, mode in FILES.items():
            assert stat.S_IMODE(z.getinfo(name).external_attr >> 16) == mode
            assert z.read(name) == content(name)
    print(out.relative_to(ROOT))


if __name__ == "__main__":
    package()
