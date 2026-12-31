using System.Globalization;
using HwCommShare.Independent.Protocol;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

// Ephemeral participant in one in-memory pairing exchange. This fixture owns
// both the newly generated phone identity and the PIN shown to the test UI.
// It has no network, radio, files, or access to the platform keychain.
internal sealed class BindingFixture : IDisposable
{
    private readonly byte[] pin = Encoding.ASCII.GetBytes(RandomNumberGenerator.GetInt32(1000000).ToString("D6", CultureInfo.InvariantCulture));
    private readonly byte[] salt = RandomNumberGenerator.GetBytes(16);
    private readonly byte[] challenge = RandomNumberGenerator.GetBytes(16);
    private readonly byte[] ephemeral = HiChainEcMath.NewEphemeralPrivate();
    private readonly byte[] seed = RandomNumberGenerator.GetBytes(32);
    private readonly LocalIdentity phone;
    private byte[] remoteChallenge = [], key = [], clientPublic = [];
    private string? client;
    private int state;
    internal bool Finished
    {
        get; private set;
    }

    internal BindingFixture(string id) => phone = Fixture.Identity() with { DeviceId = id };
    internal byte[] ShowPin() => pin.ToArray();

    internal object Exchange(JsonElement request)
    {
        int message = request.GetProperty("message").GetInt32();
        That(message == ++state && request.GetProperty("requestId").GetString() == "101203");
        That(request.GetProperty("groupId").GetString() == "synthetic");
        That(request.GetProperty("appId").GetString() == HiChainPakeV1Client.DeviceManagerGroupOwner);
        client ??= request.GetProperty("connDeviceId").GetString()!;
        That(request.GetProperty("connDeviceId").GetString() == client);
        var payload = request.GetProperty("payload");
        That(payload.GetProperty("version").GetProperty("currentVersion").GetString() == "2.0.2");
        var response = message switch
        {
            1 => Begin(),
            2 => Confirm(payload),
            3 => Bind(payload),
            _ => throw new InvalidOperationException()
        };
        response["version"] = new
        {
            minVersion = "1.0.0",
            currentVersion = "2.0.2"
        };
        return new
        {
            message = message + 0x8000,
            requestId = "101203",
            groupId = "synthetic",
            payload = response
        };
    }
    private Dictionary<string, object> Begin()
    {
        byte[] secret = HKDF.DeriveKey(HashAlgorithmName.SHA256, pin, 32, salt, "hichain_speke_base_info"u8.ToArray());
        try
        {
            byte[] pub = HiChainEcMath.Agree(ephemeral, HiChainEcMath.HashToPoint(secret));
            return new()
            {
                ["salt"] = Convert.ToHexString(salt),
                ["challenge"] = Convert.ToHexString(challenge),
                ["epk"] = Convert.ToHexString(pub)
            };
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }
    private static byte[] Field(JsonElement payload, string name) =>
        Convert.FromHexString(payload.GetProperty(name).GetString()!);

    private Dictionary<string, object> Confirm(JsonElement payload)
    {
        remoteChallenge = Field(payload, "challenge");
        var shared = HiChainEcMath.Agree(ephemeral, Field(payload, "epk"));
        byte[] keys = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 48, salt, "hichain_speke_sessionkey_info"u8.ToArray());
        try
        {
            using var mac = new HMACSHA256(keys[16..]);
            var expected = mac.ComputeHash([.. remoteChallenge, .. challenge]);
            That(CryptographicOperations.FixedTimeEquals(expected, Field(payload, "kcfData")));
            key = keys[..16];
            return new()
            {
                ["kcfData"] = Convert.ToHexString(mac.ComputeHash([.. challenge, .. remoteChallenge]))
            };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(keys);
            CryptographicOperations.ZeroMemory(shared);
        }
    }
    private Dictionary<string, object> Bind(JsonElement payload)
    {
        using var aes = new AesGcm(key, 16);
        var bytes = Field(payload, "exAuthInfo");
        byte[] plain = new byte[bytes.Length - 28];
        aes.Decrypt(bytes.AsSpan(0, 12), bytes.AsSpan(12, plain.Length), bytes.AsSpan(bytes.Length - 16),
            plain, "hichain_exchange_request"u8);
        try
        {
            var info = plain[..^64];
            using var data = JsonDocument.Parse(info);
            That(Encoding.UTF8.GetString(Field(data.RootElement, "authId")) == client);
            clientPublic = Field(data.RootElement, "authPk");
            var signed = SHA256.HashData((byte[])[.. remoteChallenge, .. challenge, .. info]);
            var verifier = new Ed25519Signer();
            verifier.Init(false, new Ed25519PublicKeyParameters(clientPublic, 0));
            verifier.BlockUpdate(signed, 0, signed.Length);
            That(verifier.VerifySignature(plain[^64..]));

            var privateKey = new Ed25519PrivateKeyParameters(seed, 0);
            byte[] ownInfo = JsonSerializer.SerializeToUtf8Bytes(new
            {
                authId = Convert.ToHexString(Encoding.UTF8.GetBytes(phone.DeviceId)),
                authPk = Convert.ToHexString(privateKey.GeneratePublicKey().GetEncoded())
            });
            var digest = SHA256.HashData((byte[])[.. challenge, .. remoteChallenge, .. ownInfo]);
            var signer = new Ed25519Signer();
            signer.Init(true, privateKey);
            signer.BlockUpdate(digest, 0, digest.Length);
            byte[] result = [.. ownInfo, .. signer.GenerateSignature()];
            var nonce = RandomNumberGenerator.GetBytes(12);
            byte[] cipher = new byte[result.Length], tag = new byte[16];
            aes.Encrypt(nonce, result, cipher, tag, "hichain_exchange_response"u8);
            return new()
            {
                ["exAuthInfo"] = Convert.ToHexString((byte[])[.. nonce, .. cipher, .. tag]),
                ["peerUserType"] = 0
            };
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
    internal void Finish(JsonElement acknowledgement)
    {
        That(state == 3 && acknowledgement.GetProperty("isFinish").GetBoolean() && acknowledgement.GetProperty("REPLY").GetInt32() == 0);
        Finished = true;
    }
    internal SyntheticPeer Reopen(PairProfile profile)
    {
        That(Finished && profile.Identity.DeviceId == client && profile.Binding.OwnPublicKey.SequenceEqual(clientPublic));
        That(profile.Binding.PeerConnDeviceId == phone.DeviceId && profile.Binding.GroupId == "synthetic");
        return new SyntheticPeer(profile, phone, seed);
    }
    public void Dispose()
    {
        foreach (byte[] bytes in new[] { pin, seed, salt, challenge, ephemeral, key, remoteChallenge })
            CryptographicOperations.ZeroMemory(bytes);
    }
}
