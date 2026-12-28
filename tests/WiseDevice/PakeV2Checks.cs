using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HonorHardware.WiseDevice;

namespace WiseDeviceChecks;

internal static class PakeV2Checks
{
    private const string BaseInfo = "hichain_speke_base_info";
    private const string SessionKeyInfo = "hichain_speke_sessionkey_info";
    private const string SharedSecretFactor = "hichain_speke_shared_secret_info";

    public static void Run()
    {
        TestP256Primitives();
        RunHandshake(WiseDeviceStaticSharedKeyMode.ReferenceAliasString);
        RunHandshake(WiseDeviceStaticSharedKeyMode.DerivedSecret);
        RunClientServerClassHandshake(WiseDeviceStaticSharedKeyMode.ReferenceAliasString);
        RunClientServerClassHandshake(WiseDeviceStaticSharedKeyMode.DerivedSecret);
        TestCertChainVerifier();
    }

    private static void TestP256Primitives()
    {
        byte[] firstPrivate = WiseDeviceP256.GeneratePrivateScalar();
        byte[] secondPrivate = WiseDeviceP256.GeneratePrivateScalar();
        byte[] firstPublic = WiseDeviceP256.MultiplyBase(firstPrivate);
        byte[] secondPublic = WiseDeviceP256.MultiplyBase(secondPrivate);
        byte[] agree1 = WiseDeviceP256.AgreeX(firstPrivate, secondPublic);
        byte[] agree2 = WiseDeviceP256.AgreeX(secondPrivate, firstPublic);
        Program.Check(agree1.Length == 32 && agree1.SequenceEqual(agree2), "P-256 ECDH should agree on X");
        byte[] hashPoint = WiseDeviceP256.HashToPoint(Enumerable.Range(0, 32).Select(i => (byte)i).ToArray());
        Program.Check(hashPoint.Length == 64 && WiseDeviceP256.IsValidPublicKey(hashPoint),
            "P-256 hash-to-point should produce a valid X||Y point");
        Program.Check(Convert.ToHexString(hashPoint) ==
                      "B94C48A8C62E3164C403878A322F8778E356B5BFDC1F87F849F5249863AAACD6" +
                      "2E448995946831476F61C17D375F9E694ACEEAF7972E64B1C736CDAA02214FD7",
            "P-256 hash-to-point should match the independently computed vector");

        using ECDsa ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] publicKey = ExportPublicKey(ecdsa);
        byte[] message = Encoding.UTF8.GetBytes("p256-signature-check");
        byte[] signature = ecdsa.SignData(message, HashAlgorithmName.SHA256);
        Program.Check(WiseDeviceP256.VerifySignature(publicKey, message, signature),
            "P-256 DER signature should verify");
        byte[] tampered = (byte[])message.Clone();
        tampered[0] ^= 0x5a;
        Program.Check(!WiseDeviceP256.VerifySignature(publicKey, tampered, signature),
            "P-256 signature should reject a modified message");
        byte[] rawSignature = ecdsa.SignData(message, HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        Program.Check(rawSignature.Length == 64 &&
                      WiseDeviceP256.VerifySignature(publicKey, message, rawSignature),
            "P-256 raw P1363 signature should also verify");
    }

    private static void RunHandshake(WiseDeviceStaticSharedKeyMode mode)
    {
        WiseDeviceIdentity clientIdentity = WiseDeviceIdentity.CreateNew();
        const string userId = "123456789012345678";
        string clientDeviceId = Repeat("0123456789ABCDEF", 4);
        string clientDevId = Repeat("FEDCBA9876543210", 4);
        string serverDeviceId = Repeat("1122334455667788", 4);
        string serverDevId = Repeat("8877665544332211", 4);
        using ECDsa serverSigner = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] serverPk = ExportPublicKey(serverSigner);
        string clientPkInfo = BuildPkInfo(clientIdentity.PublicKeyHex, userId, clientDeviceId);
        byte[] clientPkInfoSign = SignPkInfo(serverSigner, clientPkInfo);
        var material = new WiseDevicePakeV2Material(
            clientIdentity,
            userId,
            clientDeviceId,
            clientDevId,
            clientPkInfo,
            clientPkInfoSign,
            serverPk);
        RunHandshakeCore(material, serverSigner, serverDeviceId, serverDevId, mode);

        byte[] tamperedSignature = (byte[])clientPkInfoSign.Clone();
        tamperedSignature[0] ^= 0x01;
        bool rejected = false;
        try
        {
            _ = new HiChainAccountPakeV2Client(
                clientIdentity,
                userId,
                clientDeviceId,
                clientDevId,
                clientPkInfo,
                tamperedSignature,
                serverPk);
        }
        catch (CryptographicException)
        {
            rejected = true;
        }
        Program.Check(rejected, "a modified self pkInfo signature should be rejected");
    }

    internal static void RunHandshakeFromMaterial(
        WiseDevicePakeV2Material material,
        ECDsa serverSigner,
        string serverDeviceId,
        string serverDevId,
        WiseDeviceStaticSharedKeyMode mode = WiseDeviceStaticSharedKeyMode.ReferenceAliasString)
        => RunHandshakeCore(material, serverSigner, serverDeviceId, serverDevId, mode);

    private static void RunClientServerClassHandshake(WiseDeviceStaticSharedKeyMode mode)
    {
        const string userId = "123456789012345678";
        string clientDeviceId = Repeat("0123456789abcdef", 4);
        string clientDevId = Repeat("FEDCBA9876543210", 4);
        string serverDeviceId = Repeat("1122334455667788", 4);
        string serverDevId = Repeat("8877665544332211", 4);
        WiseDeviceIdentity clientIdentity = WiseDeviceIdentity.CreateNew();
        WiseDeviceIdentity serverIdentity = WiseDeviceIdentity.CreateNew();
        using ECDsa serverSigner = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] serverPk = ExportPublicKey(serverSigner);

        string clientPkInfo = BuildPkInfo(clientIdentity.PublicKeyHex, userId, clientDevId);
        byte[] clientPkInfoSign = SignPkInfo(serverSigner, clientPkInfo);
        string serverPkInfo = BuildPkInfo(serverIdentity.PublicKeyHex, userId, serverDevId);
        byte[] serverPkInfoSign = SignPkInfo(serverSigner, serverPkInfo);

        var clientMaterial = new WiseDevicePakeV2Material(
            clientIdentity, userId, clientDeviceId, clientDevId, clientPkInfo, clientPkInfoSign, serverPk);
        var serverMaterial = new WiseDevicePakeV2Material(
            serverIdentity, userId, serverDeviceId, serverDevId, serverPkInfo, serverPkInfoSign, serverPk);

        using HiChainAccountPakeV2Client client = HiChainAccountPakeV2Client.FromMaterial(clientMaterial, mode);
        using HiChainAccountPakeV2Server server = HiChainAccountPakeV2Server.FromMaterial(serverMaterial, mode);

        JsonObject msg1 = client.CreateInitialMessage();
        JsonObject msg2 = server.ProcessClientStepOne(Element(msg1));
        JsonObject msg3 = client.ProcessServerStepOne(Element(msg2));
        HiChainAccountPakeV2Result serverResult = server.ProcessClientStepTwo(Element(msg3), out JsonObject msg4);
        HiChainAccountPakeV2Result clientResult = client.ProcessServerStepTwo(Element(msg4));

        Program.Check(clientResult.SessionKey.Length == 32 &&
                      clientResult.SessionKey.SequenceEqual(serverResult.SessionKey),
            $"HiChainAccountPakeV2Client and HiChainAccountPakeV2Server should agree on 32-byte key ({mode})");
        Program.Check(serverResult.PeerUserId == userId &&
                      serverResult.PeerDevId == clientDevId &&
                      clientResult.PeerDevId == serverDevId,
            $"Server and client PAKE results should expose peer identities ({mode})");

        // Tampered client KCF must be rejected by server.
        using HiChainAccountPakeV2Client client2 = HiChainAccountPakeV2Client.FromMaterial(clientMaterial, mode);
        using HiChainAccountPakeV2Server server2 = HiChainAccountPakeV2Server.FromMaterial(serverMaterial, mode);
        JsonObject s1 = server2.ProcessClientStepOne(Element(client2.CreateInitialMessage()));
        JsonObject c2 = client2.ProcessServerStepOne(Element(s1));
        string origKcf = c2["data"]!.AsObject()["kcfData"]!.GetValue<string>();
        byte[] badKcf = Convert.FromHexString(origKcf);
        badKcf[0] ^= 0xFF;
        c2["data"]!.AsObject()["kcfData"] = Convert.ToHexString(badKcf).ToLowerInvariant();
        bool kcfRejected = false;
        try { _ = server2.ProcessClientStepTwo(Element(c2), out _); }
        catch (CryptographicException) { kcfRejected = true; }
        Program.Check(kcfRejected, $"server should reject tampered client kcfData ({mode})");
    }

    private static void TestCertChainVerifier()
    {
        using RSA rootKey = RSA.Create(2048);
        var rootReq = new System.Security.Cryptography.X509Certificates.CertificateRequest(
            "CN=Test Huawei Root CA, O=Huawei", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        rootReq.CertificateExtensions.Add(
            new System.Security.Cryptography.X509Certificates.X509BasicConstraintsExtension(true, false, 0, true));
        rootReq.CertificateExtensions.Add(
            new System.Security.Cryptography.X509Certificates.X509KeyUsageExtension(
                System.Security.Cryptography.X509Certificates.X509KeyUsageFlags.KeyCertSign |
                System.Security.Cryptography.X509Certificates.X509KeyUsageFlags.CrlSign, true));
        using var rootCert = rootReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));

        using RSA leafKey = RSA.Create(2048);
        var leafReq = new System.Security.Cryptography.X509Certificates.CertificateRequest(
            "CN=TCIS, OU=Huawei CBG Cloud Security Signer", leafKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        leafReq.CertificateExtensions.Add(
            new System.Security.Cryptography.X509Certificates.X509BasicConstraintsExtension(false, false, 0, true));
        leafReq.CertificateExtensions.Add(
            new System.Security.Cryptography.X509Certificates.X509KeyUsageExtension(
                System.Security.Cryptography.X509Certificates.X509KeyUsageFlags.DigitalSignature, true));
        using var leafCert = leafReq.Create(rootCert, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(10), [1, 2, 3, 4]);

        string chainPem = leafCert.ExportCertificatePem() + "\n" + rootCert.ExportCertificatePem();
        const string serverPkText = "{\"reeCirclePk\":[],\"version\":1}";
        byte[] sig = leafKey.SignData(Encoding.UTF8.GetBytes(serverPkText), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        string rootThumb = rootCert.GetCertHashString(HashAlgorithmName.SHA256);

        WiseDeviceCertVerificationResult verified = WiseDeviceCertVerifier.Verify(
            serverPkText, sig, chainPem, DateTimeOffset.UtcNow, [rootThumb]);
        Program.Check(verified.SignatureValid && verified.SignatureMode == "raw" &&
                      verified.WithinValidityWindow && verified.DigitalSignatureAllowed &&
                      verified.MatchesExpectedSignerIdentity && verified.ChainSelfConsistent &&
                      verified.CertificateCount == 2,
            "multi-cert PEM chain with matching root pin should verify");

        WiseDeviceCertVerificationResult wrongPin = WiseDeviceCertVerifier.Verify(
            serverPkText, sig, chainPem, DateTimeOffset.UtcNow, ["0000000000000000000000000000000000000000000000000000000000000000"]);
        Program.Check(!wrongPin.ChainSelfConsistent, "mismatched root pin should fail ChainSelfConsistent");
    }

    private static void RunHandshakeCore(
        WiseDevicePakeV2Material material,
        ECDsa serverSigner,
        string serverDeviceId,
        string serverDevId,
        WiseDeviceStaticSharedKeyMode mode)
    {
        byte[] signerPk = ExportPublicKey(serverSigner);
        Program.Check(signerPk.SequenceEqual(material.ServerPk),
            "the supplied server signer should match the material serverPk");
        string userId = material.UserId;
        string clientDeviceId = UppercaseAsciiHex(material.DeviceIdSelf);
        string clientDevId = material.DevIdSelf;
        string clientPkInfo = material.PkInfoJson;
        byte[] clientPkInfoSign = material.PkInfoSignature;

        byte[] serverStaticPrivate = WiseDeviceP256.GeneratePrivateScalar();
        byte[] serverStaticPublic = WiseDeviceP256.MultiplyBase(serverStaticPrivate);
        string serverPkInfo = BuildPkInfo(Convert.ToHexString(serverStaticPublic), userId, serverDevId);
        byte[] serverPkInfoSign = SignPkInfo(serverSigner, serverPkInfo);

        using HiChainAccountPakeV2Client client = HiChainAccountPakeV2Client.FromMaterial(material, mode);
        JsonObject clientOne = client.CreateInitialMessage();
        Program.Check(clientOne["authForm"]!.GetValue<int>() == 1 &&
                      clientOne["step"]!.GetValue<int>() == HiChainAccountPakeV2Client.StepClientOne &&
                      clientOne["userId"]!.GetValue<string>() == userId &&
                      clientOne["deviceId"]!.GetValue<string>() == clientDeviceId &&
                      clientOne["devId"]!.GetValue<string>() == clientDevId,
            "client step one should carry authForm, ids and step 0x30");
        JsonObject clientOneData = clientOne["data"]!.AsObject();
        Program.Check(clientOneData["authKeyAlgEncode"]!.GetValue<int>() == 0 &&
                      clientOneData["credentialType"]!.GetValue<int>() == material.CredentialType &&
                      clientOneData["authPkInfo"]!.GetValue<string>() == clientPkInfo &&
                      clientOneData["authPkInfoSign"]!.GetValue<string>() == Convert.ToHexString(clientPkInfoSign).ToLowerInvariant(),
            "client step one should carry the signed self pkInfo");

        JsonElement clientOneElement = Element(clientOne);
        string clientPkInfoReceived = GetString(clientOneElement, "authPkInfo");
        byte[] clientPkInfoSignReceived = ParseHex(GetString(clientOneElement, "authPkInfoSign"));
        Program.Check(WiseDevicePkInfo.VerifySignature(clientPkInfoReceived, clientPkInfoSignReceived, material.ServerPk),
            "server should verify the client pkInfo signature");
        byte[] clientDevicePk = WiseDevicePkInfo.ReadDevicePk(clientPkInfoReceived);

        byte[] staticShared = WiseDeviceP256.AgreeX(serverStaticPrivate, clientDevicePk);
        byte[] hkdfKey = mode == WiseDeviceStaticSharedKeyMode.DerivedSecret
            ? (byte[])staticShared.Clone()
            : Encoding.ASCII.GetBytes("sharedKeyAlias\0");
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        byte[] innerSecret = HKDF.DeriveKey(HashAlgorithmName.SHA256, hkdfKey, 32, salt, Encoding.ASCII.GetBytes(BaseInfo));
        byte[] basePoint = WiseDeviceP256.HashToPoint(innerSecret);
        byte[] serverEphemeralPrivate = WiseDeviceP256.GeneratePrivateScalar();
        byte[] serverEphemeralPublic = WiseDeviceP256.MultiplyBase(serverEphemeralPrivate);

        var serverOne = new JsonObject
        {
            ["authForm"] = 1,
            ["userId"] = userId,
            ["step"] = HiChainAccountPakeV2Client.StepServerOne,
            ["deviceId"] = serverDeviceId,
            ["devId"] = serverDevId,
            ["data"] = new JsonObject
            {
                ["authKeyAlgEncode"] = 0,
                ["authPkInfo"] = serverPkInfo,
                ["authPkInfoSign"] = Convert.ToHexString(serverPkInfoSign).ToLowerInvariant(),
                ["epk"] = Convert.ToHexString(serverEphemeralPublic).ToLowerInvariant(),
                ["salt"] = Convert.ToHexString(salt).ToLowerInvariant()
            }
        };

        JsonElement serverOneElement = Element(serverOne);
        JsonObject clientTwo = client.ProcessServerStepOne(serverOneElement);
        Program.Check(clientTwo["authForm"]!.GetValue<int>() == 1 &&
                      clientTwo["step"]!.GetValue<int>() == HiChainAccountPakeV2Client.StepClientTwo &&
                      clientTwo["data"]!.AsObject()["deviceId"]!.GetValue<string>() == clientDeviceId,
            "client step two should be step 0x32 and carry its device id");

        JsonElement clientTwoElement = Element(clientTwo);
        byte[] clientEpk = ParseHex(GetString(clientTwoElement, "epk"));
        byte[] clientKcfData = ParseHex(GetString(clientTwoElement, "kcfData"));
        Program.Check(clientEpk.Length == 64 && clientKcfData.Length == 32,
            "client step two should carry a 64-byte epk and 32-byte kcfData");

        byte[] serverSharedEphemeral = WiseDeviceP256.AgreeX(serverEphemeralPrivate, clientEpk);
        byte[] clientEpkX = clientEpk.AsSpan(0, 32).ToArray();
        byte[] serverEpkX = serverEphemeralPublic.AsSpan(0, 32).ToArray();
        byte[] baseX = basePoint.AsSpan(0, 32).ToArray();
        byte[] idClient = Encoding.UTF8.GetBytes(clientDevId + clientDeviceId);
        byte[] idServer = Encoding.UTF8.GetBytes(serverDevId + serverDeviceId);
        byte[] sidClient = SHA256.HashData(Concat(idClient, clientEpkX));
        byte[] sidServer = SHA256.HashData(Concat(idServer, serverEpkX));
        byte[] sid = CompareBytes(sidClient, sidServer) >= 0
            ? Concat(sidClient, sidServer)
            : Concat(sidServer, sidClient);
        byte[] shared = SHA256.HashData(Concat(sid, serverSharedEphemeral, Encoding.ASCII.GetBytes(SharedSecretFactor)));
        byte[] expectedClientProof = SHA256.HashData(Concat(
            [0x04], clientEpkX, serverEpkX, shared, baseX));
        Program.Check(expectedClientProof.SequenceEqual(clientKcfData),
            "server should verify the client PAKE proof");

        byte[] serverProof = SHA256.HashData(Concat(
            [0x03], clientEpkX, serverEpkX, shared, baseX));
        byte[] serverSessionKey = HKDF.DeriveKey(
            HashAlgorithmName.SHA256, shared, 32, salt, Encoding.ASCII.GetBytes(SessionKeyInfo));

        var serverTwo = new JsonObject
        {
            ["authForm"] = 1,
            ["step"] = HiChainAccountPakeV2Client.StepServerTwo,
            ["data"] = new JsonObject
            {
                ["kcfData"] = Convert.ToHexString(serverProof).ToLowerInvariant()
            }
        };
        JsonElement serverTwoElement = Element(serverTwo);
        HiChainAccountPakeV2Result result = client.ProcessServerStepTwo(serverTwoElement);
        Program.Check(result.SessionKey.SequenceEqual(serverSessionKey),
            "client and server should derive the same 32-byte session key");
        Program.Check(result.PeerUserId == userId &&
                      result.SelfDeviceId == clientDeviceId &&
                      result.PeerDevId == serverDevId &&
                      result.CredentialType == material.CredentialType,
            "PAKE result should expose peer/self identity fields");
    }

    internal static string BuildPkInfo(string devicePk, string userId, string deviceId)
    {
        var json = new JsonObject
        {
            ["devicePk"] = devicePk,
            ["version"] = "1.0.0",
            ["deviceId"] = deviceId,
            ["userId"] = userId
        };
        return json.ToJsonString();
    }

    internal static byte[] SignPkInfo(ECDsa signer, string pkInfo)
    {
        byte[] message = Encoding.UTF8.GetBytes(pkInfo);
        return signer.SignData(message, HashAlgorithmName.SHA256);
    }

    internal static byte[] ExportPublicKey(ECDsa ecdsa)
    {
        System.Security.Cryptography.ECParameters parameters = ecdsa.ExportParameters(false);
        byte[] x = Pad32(parameters.Q.X);
        byte[] y = Pad32(parameters.Q.Y);
        var publicKey = new byte[64];
        x.CopyTo(publicKey.AsSpan(0, 32));
        y.CopyTo(publicKey.AsSpan(32, 32));
        return publicKey;
    }

    private static byte[] Pad32(byte[]? value)
    {
        if (value is null)
            throw new CryptographicException("Missing P-256 coordinate.");
        if (value.Length == 32)
            return (byte[])value.Clone();
        if (value.Length > 32)
            throw new CryptographicException("Oversized P-256 coordinate.");
        var result = new byte[32];
        value.CopyTo(result.AsSpan(32 - value.Length));
        return result;
    }

    private static JsonElement Element(JsonNode node)
    {
        using JsonDocument document = JsonDocument.Parse(node.ToJsonString());
        return document.RootElement.Clone();
    }

    private static string GetString(JsonElement message, string name)
    {
        if (message.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String)
            return value.GetString() ?? throw new InvalidDataException($"Empty field {name}.");
        if (message.TryGetProperty("data", out JsonElement data) &&
            data.ValueKind == JsonValueKind.Object &&
            data.TryGetProperty(name, out value) &&
            value.ValueKind == JsonValueKind.String)
            return value.GetString() ?? throw new InvalidDataException($"Empty field {name}.");
        throw new InvalidDataException($"Missing field {name}.");
    }

    private static byte[] ParseHex(string text) => Convert.FromHexString(text);

    private static string Repeat(string value, int count) => string.Concat(Enumerable.Repeat(value, count));

    private static string UppercaseAsciiHex(string value)
    {
        var characters = value.ToCharArray();
        for (int index = 0; index < characters.Length; index++)
        {
            if (characters[index] is >= 'a' and <= 'f')
                characters[index] = (char)('A' + (characters[index] - 'a'));
        }
        return new string(characters);
    }

    private static byte[] Concat(params byte[][] parts)
    {
        int length = parts.Sum(part => part.Length);
        var result = new byte[length];
        int offset = 0;
        foreach (byte[] part in parts)
        {
            part.CopyTo(result, offset);
            offset += part.Length;
        }
        return result;
    }

    private static int CompareBytes(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        if (left.Length != right.Length)
            return left.Length.CompareTo(right.Length);
        return left.SequenceCompareTo(right);
    }
}
