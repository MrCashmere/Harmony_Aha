using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HonorHardware.WiseDevice;

/// <summary>
/// Selects the static-key input used by the account PAKE v2 HKDF step.
/// The reference C implementation stores the ECDH result under sharedKeyAlias and
/// then calls HKDF with the alias bytes and isAlias=false; ReferenceAliasString mirrors
/// that observed behavior. DerivedSecret uses the actual ECDH X coordinate instead.
/// </summary>
public enum WiseDeviceStaticSharedKeyMode
{
    ReferenceAliasString = 0,
    DerivedSecret = 1
}

public sealed record HiChainAccountPakeV2Result(
    byte[] SessionKey,
    string PeerUserId,
    string SelfDeviceId,
    string PeerDevId,
    int CredentialType);

/// <summary>
/// Clean-room port of the account-related authForm=1 PAKE v2 client from OpenHarmony
/// deviceauth. It supports the standard three-message exchange:
/// client step1 (0x30) -> server step1 (0x31) -> client step2 (0x32) -> server step2 (0x33).
/// A server implementation is intentionally not part of this production class; the
/// checks project provides a protocol counterpart for loopback verification.
/// </summary>
public sealed class HiChainAccountPakeV2Client : IDisposable
{
    public const int AuthForm = 1;
    public const int CredentialTypeAsymmetric = 2;
    public const int AlgEcc = 0;
    public const int StepClientOne = 0x0030;
    public const int StepServerOne = 0x0031;
    public const int StepClientTwo = 0x0032;
    public const int StepServerTwo = 0x0033;

    private const byte KcfClient = 0x04;
    private const byte KcfServer = 0x03;
    private const string BaseInfo = "hichain_speke_base_info";
    private const string SessionKeyInfo = "hichain_speke_sessionkey_info";
    private const string SharedSecretFactor = "hichain_speke_shared_secret_info";
    private const string SharedKeyAlias = "sharedKeyAlias";
    private const int StateBegin = 0;
    private const int StateAfterClientOne = 1;
    private const int StateAfterClientTwo = 2;
    private const int StateDone = 3;
    private const int StateDisposed = 99;

    private readonly WiseDeviceIdentity identity;
    private readonly string userIdSelf;
    private readonly string deviceIdSelf;
    private readonly string devIdSelf;
    private readonly string pkInfoSelf;
    private readonly byte[] pkInfoSignSelf;
    private readonly byte[] serverPk;
    private readonly int credentialType;
    private readonly WiseDeviceStaticSharedKeyMode staticMode;

    private int state;
    private string userIdPeer = string.Empty;
    private string deviceIdPeer = string.Empty;
    private string devIdPeer = string.Empty;
    private byte[] salt = [];
    private byte[] epkSelf = [];
    private byte[] epkPeer = [];
    private byte[] basePoint = [];
    private byte[] sharedSecret = [];

    public HiChainAccountPakeV2Client(
        WiseDeviceIdentity identity,
        string userIdSelf,
        string deviceIdSelf,
        string devIdSelf,
        string pkInfoSelf,
        ReadOnlyMemory<byte> pkInfoSignSelf,
        ReadOnlyMemory<byte> serverPk,
        int credentialType = CredentialTypeAsymmetric,
        WiseDeviceStaticSharedKeyMode staticMode = WiseDeviceStaticSharedKeyMode.ReferenceAliasString)
    {
        this.identity = identity ?? throw new ArgumentNullException(nameof(identity));
        this.userIdSelf = ValidateId(userIdSelf, nameof(userIdSelf), 64);
        // The reference server uppercases a-f in the peer's deviceId before
        // computing the SID. Canonicalize self the same way so a lower-case
        // caller-supplied UDID still agrees on the same SID.
        this.deviceIdSelf = UppercaseAsciiHex(ValidateId(deviceIdSelf, nameof(deviceIdSelf), 4096));
        this.devIdSelf = ValidateId(devIdSelf, nameof(devIdSelf), 4096);
        this.pkInfoSelf = pkInfoSelf ?? throw new ArgumentNullException(nameof(pkInfoSelf));
        if (string.IsNullOrWhiteSpace(pkInfoSelf))
            throw new ArgumentException("pkInfoSelf is required.", nameof(pkInfoSelf));
        if (pkInfoSignSelf.Length is 0 or > 256)
            throw new ArgumentException("pkInfoSignSelf must contain a P-256 signature.", nameof(pkInfoSignSelf));
        this.pkInfoSignSelf = pkInfoSignSelf.ToArray();
        this.serverPk = serverPk.ToArray();
        if (!WiseDeviceP256.IsValidPublicKey(this.serverPk))
            throw new ArgumentException("serverPk is not a valid P-256 public key.", nameof(serverPk));
        if (credentialType <= 0)
            throw new ArgumentOutOfRangeException(nameof(credentialType));
        if (staticMode is not WiseDeviceStaticSharedKeyMode.ReferenceAliasString and
            not WiseDeviceStaticSharedKeyMode.DerivedSecret)
            throw new ArgumentOutOfRangeException(nameof(staticMode));
        this.credentialType = credentialType;
        this.staticMode = staticMode;

        byte[] pkInInfo = WiseDevicePkInfo.ReadDevicePk(pkInfoSelf);
        if (!CryptographicOperations.FixedTimeEquals(pkInInfo, identity.PublicKey))
            throw new CryptographicException("pkInfo.devicePk does not match the local P-256 identity.");
        if (!WiseDevicePkInfo.VerifySignature(pkInfoSelf, this.pkInfoSignSelf, this.serverPk))
            throw new CryptographicException("The self pkInfo signature is invalid for serverPk.");
        state = StateBegin;
    }

    public static HiChainAccountPakeV2Client FromMaterial(
        WiseDevicePakeV2Material material,
        WiseDeviceStaticSharedKeyMode staticMode = WiseDeviceStaticSharedKeyMode.ReferenceAliasString)
    {
        ArgumentNullException.ThrowIfNull(material);
        return new HiChainAccountPakeV2Client(
            material.Identity,
            material.UserId,
            material.DeviceIdSelf,
            material.DevIdSelf,
            material.PkInfoJson,
            material.PkInfoSignature,
            material.ServerPk,
            material.CredentialType,
            staticMode);
    }

    public static HiChainAccountPakeV2Client FromRegistration(
        WiseDeviceRegistration registration,
        WiseDeviceIdentity identity,
        string deviceIdSelf,
        int credentialType = CredentialTypeAsymmetric,
        WiseDeviceStaticSharedKeyMode staticMode = WiseDeviceStaticSharedKeyMode.ReferenceAliasString)
    {
        ArgumentNullException.ThrowIfNull(registration);
        return FromMaterial(registration.CreatePakeV2Material(identity, deviceIdSelf, credentialType), staticMode);
    }

    public JsonObject CreateInitialMessage()
    {
        EnsureState(StateBegin);
        var data = new JsonObject
        {
            ["authKeyAlgEncode"] = AlgEcc,
            ["credentialType"] = credentialType,
            ["authPkInfo"] = pkInfoSelf,
            ["authPkInfoSign"] = HexLower(pkInfoSignSelf)
        };
        var message = new JsonObject
        {
            ["authForm"] = AuthForm,
            ["userId"] = userIdSelf,
            ["step"] = StepClientOne,
            ["deviceId"] = deviceIdSelf,
            ["devId"] = devIdSelf,
            ["data"] = data
        };
        state = StateAfterClientOne;
        return message;
    }

    public JsonObject ProcessServerStepOne(JsonElement message)
    {
        EnsureState(StateAfterClientOne);
        try
        {
            EnsureObject(message, "server step one");
            EnsureNoError(message);
            RequireInt(message, "authForm", AuthForm);
            RequireInt(message, "step", StepServerOne);

            string peerUserId = ValidateId(RequireString(message, "userId"), "peer userId", 64);
            string peerDeviceId = UppercaseAsciiHex(ValidateId(RequireString(message, "deviceId"), "peer deviceId", 4096));
            string peerDevId = ValidateId(RequireString(message, "devId"), "peer devId", 4096);
            string peerPkInfo = RequireString(message, "authPkInfo");
            byte[] peerPkInfoSign = RequireHex(message, "authPkInfoSign", 256);
            byte[] peerEpk = RequireHex(message, "epk", WiseDeviceP256.PublicKeySize);
            if (peerEpk.Length != WiseDeviceP256.PublicKeySize)
                throw new InvalidDataException("Peer ephemeral public key is not 64 bytes.");
            byte[] peerSalt = RequireHex(message, "salt", 16);
            if (peerSalt.Length != 16)
                throw new InvalidDataException("PAKE salt is not 16 bytes.");
            if (!WiseDeviceP256.IsValidPublicKey(peerEpk))
                throw new CryptographicException("Peer ephemeral public key is invalid.");

            if (!WiseDevicePkInfo.VerifySignature(peerPkInfo, peerPkInfoSign, serverPk))
                throw new CryptographicException("Peer pkInfo signature verification failed.");
            byte[] peerDevicePk = WiseDevicePkInfo.ReadDevicePk(peerPkInfo);
            if (!WiseDeviceP256.IsValidPublicKey(peerDevicePk))
                throw new CryptographicException("Peer devicePk is not a valid P-256 point.");

            byte[]? staticShared = null;
            byte[]? hkdfKey = null;
            byte[]? innerSecret = null;
            byte[]? ephemeralPrivate = null;
            byte[]? tmpShared = null;
            byte[]? shared = null;
            byte[]? basePoint = null;
            byte[]? clientEpk = null;
            try
            {
                staticShared = identity.DeriveSharedSecretX(peerDevicePk);
                hkdfKey = staticMode == WiseDeviceStaticSharedKeyMode.DerivedSecret
                    ? (byte[])staticShared.Clone()
                    : Encoding.ASCII.GetBytes(SharedKeyAlias + "\0");
                innerSecret = HKDF.DeriveKey(
                    HashAlgorithmName.SHA256,
                    hkdfKey,
                    32,
                    peerSalt,
                    Encoding.ASCII.GetBytes(BaseInfo));
                basePoint = WiseDeviceP256.HashToPoint(innerSecret);

                ephemeralPrivate = WiseDeviceP256.GeneratePrivateScalar();
                clientEpk = WiseDeviceP256.MultiplyBase(ephemeralPrivate);
                tmpShared = WiseDeviceP256.AgreeX(ephemeralPrivate, peerEpk);

                byte[] idSelf = Encoding.UTF8.GetBytes(devIdSelf + deviceIdSelf);
                byte[] idPeer = Encoding.UTF8.GetBytes(peerDevId + peerDeviceId);
                byte[] clientEpkX = clientEpk.AsSpan(0, 32).ToArray();
                byte[] serverEpkX = peerEpk.AsSpan(0, 32).ToArray();
                byte[] sidSelf = SHA256.HashData(Concat(idSelf, clientEpkX));
                byte[] sidPeer = SHA256.HashData(Concat(idPeer, serverEpkX));
                byte[] sid = CompareBytes(sidSelf, sidPeer) >= 0
                    ? Concat(sidSelf, sidPeer)
                    : Concat(sidPeer, sidSelf);
                shared = SHA256.HashData(Concat(sid, tmpShared, Encoding.ASCII.GetBytes(SharedSecretFactor)));
                byte[] baseX = basePoint.AsSpan(0, 32).ToArray();
                byte[] proof = SHA256.HashData(Concat(
                    [KcfClient], clientEpkX, serverEpkX, shared, baseX));

                this.salt = peerSalt;
                this.epkSelf = clientEpk;
                this.epkPeer = peerEpk;
                this.basePoint = basePoint;
                this.sharedSecret = shared;
                this.userIdPeer = peerUserId;
                this.deviceIdPeer = peerDeviceId;
                this.devIdPeer = peerDevId;

                var data = new JsonObject
                {
                    ["kcfData"] = HexLower(proof),
                    ["deviceId"] = deviceIdSelf,
                    ["epk"] = HexLower(clientEpk)
                };
                var output = new JsonObject
                {
                    ["authForm"] = AuthForm,
                    ["step"] = StepClientTwo,
                    ["data"] = data
                };
                state = StateAfterClientTwo;
                return output;
            }
            finally
            {
                Zero(staticShared, hkdfKey, innerSecret, ephemeralPrivate, tmpShared);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public HiChainAccountPakeV2Result ProcessServerStepTwo(JsonElement message)
    {
        EnsureState(StateAfterClientTwo);
        try
        {
            EnsureObject(message, "server step two");
            EnsureNoError(message);
            RequireInt(message, "authForm", AuthForm);
            RequireInt(message, "step", StepServerTwo);
            byte[] peerKcfData = RequireHex(message, "kcfData", 32);
            if (peerKcfData.Length != 32)
                throw new InvalidDataException("Server kcfData is not 32 bytes.");

            byte[] clientEpkX = epkSelf.AsSpan(0, 32).ToArray();
            byte[] serverEpkX = epkPeer.AsSpan(0, 32).ToArray();
            byte[] baseX = basePoint.AsSpan(0, 32).ToArray();
            byte[] expected = SHA256.HashData(Concat(
                [KcfServer], clientEpkX, serverEpkX, sharedSecret, baseX));
            if (!CryptographicOperations.FixedTimeEquals(expected, peerKcfData))
                throw new CryptographicException("Server PAKE proof verification failed.");

            byte[] sessionKey = HKDF.DeriveKey(
                HashAlgorithmName.SHA256,
                sharedSecret,
                32,
                salt,
                Encoding.ASCII.GetBytes(SessionKeyInfo));
            var result = new HiChainAccountPakeV2Result(
                sessionKey,
                userIdPeer,
                deviceIdSelf,
                devIdPeer,
                credentialType);
            state = StateDone;
            CryptographicOperations.ZeroMemory(sharedSecret);
            sharedSecret = [];
            CryptographicOperations.ZeroMemory(basePoint);
            basePoint = [];
            return result;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (state == StateDisposed)
            return;
        Zero(salt, epkSelf, epkPeer, basePoint, sharedSecret);
        salt = [];
        epkSelf = [];
        epkPeer = [];
        basePoint = [];
        sharedSecret = [];
        state = StateDisposed;
    }

    private void EnsureState(int expected)
    {
        if (state == StateDisposed)
            throw new ObjectDisposedException(nameof(HiChainAccountPakeV2Client));
        if (state != expected)
            throw new InvalidOperationException("Unexpected account PAKE v2 state.");
    }

    private static string ValidateId(string value, string name, int maxBytes)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Contains('\0'))
            throw new ArgumentException($"{name} must be a non-empty string without NUL.", name);
        if (Encoding.UTF8.GetByteCount(value) > maxBytes)
            throw new ArgumentException($"{name} is too long.", name);
        return value;
    }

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

    private static string HexLower(ReadOnlySpan<byte> value)
        => Convert.ToHexString(value).ToLowerInvariant();

    private static byte[] Concat(params byte[][] parts)
    {
        int length = 0;
        foreach (byte[] part in parts)
            length += part.Length;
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

    private static void Zero(params byte[]?[] values)
    {
        foreach (byte[]? value in values)
        {
            if (value is not null)
                CryptographicOperations.ZeroMemory(value);
        }
    }

    private static void EnsureObject(JsonElement message, string label)
    {
        if (message.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException($"{label} is not a JSON object.");
    }

    private static void EnsureNoError(JsonElement message)
    {
        if (TryGetField(message, "errorCode", out JsonElement errorCode) ||
            TryGetField(message, "error_code", out errorCode))
        {
            if (errorCode.ValueKind == JsonValueKind.Number)
                throw new InvalidDataException($"Peer rejected account PAKE v2 with error {errorCode.GetRawText()}.");
            throw new InvalidDataException("Peer rejected account PAKE v2.");
        }
    }

    private static void RequireInt(JsonElement message, string name, int expected)
    {
        if (!TryGetField(message, name, out JsonElement value) || value.ValueKind != JsonValueKind.Number ||
            !value.TryGetInt32(out int actual) || actual != expected)
            throw new InvalidDataException($"Expected {name}={expected}.");
    }

    private static string RequireString(JsonElement message, string name)
    {
        if (!TryGetField(message, name, out JsonElement value) || value.ValueKind != JsonValueKind.String)
            throw new InvalidDataException($"Missing string field {name}.");
        string? text = value.GetString();
        if (string.IsNullOrEmpty(text))
            throw new InvalidDataException($"Empty string field {name}.");
        return text;
    }

    private static byte[] RequireHex(JsonElement message, string name, int maximumBytes)
    {
        string text = RequireString(message, name);
        if (text.Length % 2 != 0 || text.Length > maximumBytes * 2)
            throw new InvalidDataException($"Invalid hex field {name}.");
        try
        {
            return Convert.FromHexString(text);
        }
        catch (FormatException exception)
        {
            throw new InvalidDataException($"Invalid hex field {name}.", exception);
        }
    }

    private static bool TryGetField(JsonElement message, string name, out JsonElement value)
    {
        if (message.TryGetProperty(name, out value))
            return true;
        if (message.TryGetProperty("data", out JsonElement data) &&
            data.ValueKind == JsonValueKind.Object &&
            data.TryGetProperty(name, out value))
            return true;
        value = default;
        return false;
    }
}
