using System.Security.Cryptography;
using Windows.Devices.Bluetooth;

namespace HmsDiscovery;

internal static class AccountChecks
{
    internal static int Run()
    {
        static void Require(bool valid, string scenario)
        {
            if (!valid) throw new InvalidDataException(scenario);
        }

        var digest = SHA256.HashData("synthetic account"u8);
        var other = (byte[])digest.Clone();
        other[6] ^= 1;
        var share = new Endpoint(1, BluetoothAddressType.Random);
        var radar = new Endpoint(2, BluetoothAddressType.Random);
        byte[] device = [1, 2, 3, 4, 5, 6, 7, 8];
        byte[] frame = [14, 0, 0, 0, 0, 0, 0, 0, 0, 6, ..device[..6], 0x27, ..digest[..7]];
        byte[] companion = [0x2f, 3, 0, 3, ..device, 0];
        byte[] fdee = [0xee, 0xfd, 6, 5, 0xa9, ..digest[..2], 0, 0, 0x10, 0, 0, 0, 14, ..device];
        var hints = new AccountHints();
        hints.Add(share, companion, digest);
        hints.Add(share, frame, digest);
        hints.Add(radar, fdee, digest);
        static uint Unused(string _) => throw new InvalidOperationException("Unexpected account call");
        string[] single = ["synthetic", "123456"];
        Require(HmsAccount.SelectAccount(single, 9, Unused) == null, "unverified or unavailable SDK");
        Require(HmsAccount.SelectAccount(single, 1, Unused) == null, "explicit logout");
        Require(HmsAccount.SelectAccount(single, 0, _ => 0) == null, "failed negative control");
        Require(HmsAccount.SelectAccount(single, 0, n => n == "123456" ? 0u : 11u) == "123456", "current account");
        Require(HmsAccount.SelectAccount([..single, "987654"], 0, n => n.Length == 6 ? 0u : 11u) == null, "ambiguous account");
        var matches = hints.Resolve();
        Require(matches.AddressCount == 2 && matches.Devices[share] == matches.Devices[radar], "rotating addresses");
        Require(matches.Linkable.SetEquals([share]), "only the full share hint can enroll");
        Require(!matches.IsCandidate(1, BluetoothAddressType.Public), "address type");
        Guid id = Guid.NewGuid();
        var tag = PhoneLink.Tag(digest, matches.Devices[share], 3, id);
        var phones = new (ulong, Guid)[] { (3, id) };
        AccountScan.Link(matches, [], phones, other, tag);
        AccountScan.Link(matches, [], [(3, Guid.NewGuid())], digest, tag);
        AccountScan.Link(matches, [(1, id)], [(3, id), (4, id)], digest, tag);
        Require(matches.PairedPhoneCount == 0, "account change, pairing change or ambiguous container");
        AccountScan.Link(matches, [], phones, digest, tag);
        Require(matches.IsPairedPhone(3), "confirmed association");
        var windows = hints.Resolve();
        AccountScan.Link(windows, [(2, id)], phones, digest, null);
        Require(windows.IsPairedPhone(3), "Windows association");
        hints.Add(share, frame, other);
        Require(hints.Resolve().AddressCount == 0, "contradictory account on shared device");

        var bad = new AccountHints();
        bad.Add(share, frame, other);
        bad.Add(radar, fdee[..^1], digest);
        var anonymous = SHA256.HashData("0"u8);
        anonymous.AsSpan(0, 2).CopyTo(fdee.AsSpan(5));
        bad.Add(radar, fdee, anonymous);
        Require(bad.Resolve().AddressCount == 0,
            "wrong seventh byte, short packet or anonymous");
        var mismatch = new AccountHints();
        companion[4] ^= 1;
        mismatch.Add(share, frame, digest);
        mismatch.Add(share, companion, digest);
        Require(mismatch.Resolve().AddressCount == 0, "conflicting device hints");

        // Non-destructive streaming snapshots & cryptographic session helpers.
        var streaming = new AccountHints();
        streaming.Add(radar, [0xee, 0xfd, 6, 5, 0xa9, ..digest[..2], 0, 0, 0x10, 0, 0, 0, 14, ..device], digest);
        var mid = streaming.Resolve();
        Require(mid.AddressCount == 1 && mid.ReportCount == 1, "mid-scan snapshot");
        streaming.Add(share, [0x2f, 3, 0, 3, ..device, 0], digest);
        streaming.Add(share, frame, digest);
        var after = streaming.Resolve();
        Require(after.AddressCount == 2 && after.ReportCount == 2, "final snapshot after mid-scan");
        using (var validSession = new AccountSession(digest))
        {
            Require(validSession.IsValidNonAnonymous, "valid session");
            Require(validSession.MatchesAccountHashHex(Convert.ToHexString(digest).ToLowerInvariant()), "matching hex");
            Require(!validSession.MatchesAccountHashHex(Convert.ToHexString(other)), "wrong hex");
            Require(!validSession.MatchesAccountHashHex(Convert.ToHexString(anonymous)), "anonymous hex");
            Require(!validSession.MatchesAccountHashHex("not-hex"), "invalid hex");
            var tag1 = validSession.ComputeTrustTag("ctx"u8);
            var tag2 = HMACSHA256.HashData(digest, "ctx"u8);
            Require(CryptographicOperations.FixedTimeEquals(tag1, tag2), "trust tag");
        }
        using (var anonSession = new AccountSession(anonymous))
            Require(!anonSession.IsValidNonAnonymous && !anonSession.MatchesAccountHashHex(Convert.ToHexString(anonymous)), "reject anonymous session");

        // Incoming same-account trust verifier checks (Path A broadcast + Path B container HMAC).
        byte[] containerTag = PhoneLink.ContainerTag(digest, 3, id);
        var singlePaired = new (ulong, Guid)[] { (3, id) };
        Require(IncomingTrustVerifier.EvaluateIncomingTrust(true, digest, 1, BluetoothAddressType.Random, id, true, singlePaired, tag, containerTag, matches).Trusted,
            "trusted via broadcast + container");
        Require(IncomingTrustVerifier.EvaluateIncomingTrust(true, digest, 99, BluetoothAddressType.Random, id, true, singlePaired, tag, containerTag, null).Trusted,
            "trusted via paired container v2 HMAC");
        Require(!IncomingTrustVerifier.EvaluateIncomingTrust(false, digest, 99, BluetoothAddressType.Random, id, true, singlePaired, tag, containerTag, null).Trusted,
            "reject when HMS session invalid");
        Require(!IncomingTrustVerifier.EvaluateIncomingTrust(true, other, 99, BluetoothAddressType.Random, id, true, singlePaired, tag, containerTag, null).Trusted,
            "reject when account digest changed");
        Require(!IncomingTrustVerifier.EvaluateIncomingTrust(true, digest, 99, BluetoothAddressType.Random, Guid.NewGuid(), true, singlePaired, tag, containerTag, null).Trusted,
            "reject when container mismatches");
        Require(!IncomingTrustVerifier.EvaluateIncomingTrust(true, digest, 99, BluetoothAddressType.Random, id, false, singlePaired, tag, containerTag, null).Trusted,
            "reject unpaired device without broadcast match");
        Require(!IncomingTrustVerifier.EvaluateIncomingTrust(true, digest, 99, BluetoothAddressType.Random, id, true, [(3, id), (4, Guid.NewGuid())], tag, containerTag, null).Trusted,
            "reject ambiguous multiple paired phones");
        Require(!IncomingTrustVerifier.EvaluateIncomingTrust(true, digest, 99, BluetoothAddressType.Random, id, true, singlePaired, null, null, null).Trusted,
            "reject when unlinked");

        Console.WriteLine("HMS discovery checks passed.");
        return 0;
    }
}
