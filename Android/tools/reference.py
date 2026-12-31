#!/usr/bin/env python3
"""Materialise only the PIN/GO profile of the pinned upstream Git object.

No code is executed from the upstream checkout. Only the listed source files
are compiled. Local changes, build scripts, binaries and Windows launchers are
never read. Numbered edits are valid only for this reviewed Git commit.
"""
import io
import os
from pathlib import Path
import subprocess
import tarfile

ROOT = Path(__file__).resolve().parents[1]
REV = "4906834406aadac195937849d564a86b079ae90c"
REMOTE = "https://github.com/flypigJ/commshare.git"
WORK = ROOT / ".work"
DEST = WORK / "reference"
SOURCES = {
    "Crypto": "HiChainBindExchange HiChainEcMath HiChainPakeV1Client HiChainPskEcV1Client HiChainPskEcV1Server",
    "Protocol": "AuthenticatedProxyProtocol DeviceManagerProtocol ProxyControl",
    "Identity": "IndependentBindingStore SameAccountTrustStore",
    "Pairing": "DeviceManagerPairing IndependentAuthentication",
    "Engine": "PhoneJoin InterfaceQuery",
    "Transport": """AuthConversation AuthenticatedSessionContext BrControl BrNodeInfoCodec
        BrProxyApplicationService BrSessionInbox CapabilityNegotiation DataCallSetup
        DirectByteSession IApplicationByteSession LocalP2pServiceProfile MobileHandshake
        ModemControlState NetworkActivation NetworkControl OwnedP2pLinkLease P2pAuthJson
        P2pAuthRole P2pAuthenticatedChannel P2pTcpAuthenticationServer PairedSharingSession
        PeerRouteConfiguration RilEnvelope RilInitialization SessionProbe SharedModemRuntime
        SoftBusFrames SoftBusSessionCipher TcpDirectBusinessService TcpDirectDataCodec
        TcpDirectProtocol WifiDirectGoCodec WifiDirectNegotiation""",
}


def replace_lines(text, edits):
    lines = text.splitlines(keepends=True)
    end = len(lines) + 1
    for start, stop, replacement in sorted(edits, reverse=True):
        if not 0 < start <= stop < end:
            raise ValueError("overlapping or invalid adaptation")
        lines[start-1:stop] = [replacement + "\n"] if replacement else []
        end = start
    return "".join(lines)


def android_profile(name, src):
    # Authorisation is always the upstream interactive six-digit PIN profile.
    # No Windows DPAPI/account providers or diagnostic-only sessions are built.
    if name == "DeviceManagerPairing":
        return replace_lines(src, [
            (20, 20, "        string stateDirectory, PairingUi ui, CancellationToken cancellationToken)"),
            (22, 23, ""),
            (51, 51, "        Task Progress(string outcome)"),
            (54, 61, "            ui.Progress(outcome);\n            return Task.CompletedTask;"),
            (291, 291, "                    pinRead = ui.ReadOnceAsync(deadline.Token);"),
        ])
    if name == "IndependentAuthentication":
        # Leave the paired HiChain PSK challenge, account hash validation,
        # encrypted node checks, close ACK and all identity comparisons intact.
        src = replace_lines(src, [
            (4, 4, ""), (18, 19, "        string? accountProofStateDirectory = null, bool requireAccountProof = false, long? localAccountId = null)"),
            (27, 43, ""), (149, 170, '                    if (probeP2pInterface || probeSession) throw new NotSupportedException();'),
            (256, 262, ""), (266, 276, ""), (289, 346, ""), (404, 404, ""),
        ])
        return src.replace("(crypto.Authenticated || accountPakeCompleted)", "crypto.Authenticated").replace("accountPakeCompleted ? 1 : 0", "0")
    if name == "P2pTcpAuthenticationServer":
        return replace_lines(src, [
            (5, 5, ""), (54, 55, "        Func<P2pAuthenticatedContext,CancellationToken,Task<object>>? continuation=null)"),
            (63, 67, ""), (118, 140, ""),
        ]).replace("accountPakeServer?.Dispose();", "")
    if name == "SessionProbe":
        # Only the actual wire session names are shared with the Windows probe.
        return "namespace HwCommShare.Independent;\n" + "".join(src.splitlines(keepends=True)[45:50]) + "}\n"
    if name == "IndependentBindingStore":
        return "".join(src.splitlines(keepends=True)[:263]).replace(".dpapi", ".sealed")
    if name == "PeerRouteConfiguration":
        # Keep the wire codec and base class. Android validates its assigned
        # source via the group callback and the live module interface lease.
        return replace_lines(src, [(14, 38, "")])
    return src


def repo(path):
    return ["git", "-C", str(path), "--no-replace-objects"]


def has_revision(git):
    return subprocess.run(git + ["cat-file", "-e", REV + "^{commit}"],
                          env={**os.environ, "GIT_NO_LAZY_FETCH": "1"},
                          stderr=subprocess.DEVNULL).returncode == 0


def source_repo():
    if "COMMSHARE_UPSTREAM" in os.environ:
        git = repo(Path(os.environ["COMMSHARE_UPSTREAM"]).resolve())
        if not has_revision(git):
            raise SystemExit(f"COMMSHARE_UPSTREAM does not contain {REV}")
        return git
    # Full Harmony_Aha clones already contain the reviewed upstream commit.
    # Never build from a moving HEAD or fetch into the user's working repo.
    git = repo(ROOT.parent)
    if (ROOT.parent / ".git").exists() and has_revision(git):
        print("Using pinned commit from Harmony_Aha history")
        return git
    cache = WORK / "upstream"
    if not cache.exists():
        subprocess.run(["git", "init", "-q", str(cache)], check=True)
    if not (cache / ".git").is_dir():
        raise SystemExit("Expected a Git checkout in .work/upstream")
    git = repo(cache)
    if not has_revision(git):
        subprocess.run(git + ["fetch", "--depth=1", "--no-tags", REMOTE, REV], check=True)
    return git


def main():
    WORK.mkdir(exist_ok=True)
    git = source_repo()
    files = {f"src/{folder}/{name}.cs": name for folder, names in SOURCES.items() for name in names.split()}
    files["notices/BouncyCastle-LICENSE.md"] = "BC"
    files["tests/PairedLink/Program.cs"] = "PairedLink"
    data = subprocess.check_output(git + ["archive", "--format=tar", REV, "--", *files])
    DEST.mkdir(exist_ok=True)
    with tarfile.open(fileobj=io.BytesIO(data), mode="r:") as tree:
        for file, name in files.items():
            src = tree.extractfile(file).read().decode("utf-8-sig")
            if name == "PairedLink":
                # Keep upstream's own synthetic peer tests and adapt only the
                # local identity constructor. These are never included in the APK.
                old = "new LocalIdentity(1, new string('A', 64), Guid.NewGuid().ToString(), DateTimeOffset.UtcNow)"
                if src.count(old) != 1:
                    raise ValueError("PairedLink fixture changed")
                src = src.replace(old, "new LocalIdentity(new string('A', 64), new string('a', 64))")
                (WORK / "PairedLink.cs").write_text(src + "\nawait Lab.RunAsync();\n", encoding="utf-8")
                continue
            output = DEST / ("BouncyCastle-LICENSE.md" if name == "BC" else name + ".cs")
            new = android_profile(name, src)
            if not output.exists() or output.read_text() != new:
                output.write_text(new, encoding="utf-8")
    expected = {name + ".cs" for name in files.values() if name not in ("BC", "PairedLink")}
    if set(p.name for p in DEST.glob("*.cs")) != expected:
        raise SystemExit("Unrecognised files in .work/reference, move them before building")
    print(f"CommShare {REV}  ·  PIN / group owner  ·  {len(expected)} source units")


if __name__ == "__main__":
    main()
