using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HonorHardware.WiseDevice;

/// <summary>
/// Clean-room port of the account-related authForm=1 PAKE v2 server from OpenHarmony
/// deviceauth (pake_v2_auth_server_task.c). It performs the server side of:
/// client step1 (0x30) -> server step1 (0x31) -> client step2 (0x32) -> server step2 (0x33).
/// </summary>
public sealed class HiChainAccountPakeV2Server : IDisposable
{
    public const int AuthForm = HiChainAccountPakeV2Client.AuthForm;
    public const int CredentialTypeAsymmetric = HiChainAccountPakeV2Client.CredentialTypeAsymmetric;
    public const int AlgEcc = HiChainAccountPakeV2Client.AlgEcc;
    public const int StepClientOne = HiChainAccountPakeV2Client.StepClientOne;
    public const int StepServerOne = HiChainAccountPakeV2Client.StepServerOne;
    public const int StepClientTwo = HiChainAccountPakeV2Client.StepClientTwo;
    public const int StepServerTwo = HiChainAccountPakeV2Client.StepServerTwo;

    private const byte KcfClient = 0x04;
    private const byte KcfServer = 0x03;
    private const string BaseInfo = "hichain_speke_base_info";
    private const string SessionKeyInfo = "hichain_speke_sessionkey_info";
    private const string SharedSecretFactor = "hichain_speke_shared_secret_info";
    private const string SharedKeyAlias = "sharedKeyAlias";
    private const int StateBegin = 0;
    private const int StateAfterServerOne = 1;
    private const int StateDone = 2;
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
    private byte[] ephemeralPrivate = [];
    private byte[] epkSelf = [];
    private byte[] basePoint = [];

    public HiChainAccountPakeV2Server(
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

    public static HiChainAccountPakeV2Server FromMaterial(
        WiseDevicePakeV2Material material,
        WiseDeviceStaticSharedKeyMode staticMode = WiseDeviceStaticSharedKeyMode.ReferenceAliasString)
    {
        ArgumentNullException.ThrowIfNull(material);
        return new HiChainAccountPakeV2Server(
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

    public static HiChainAccountPakeV2Server FromRegistration(
        WiseDeviceRegistration registration,
        WiseDeviceIdentity identity,
        string deviceIdSelf,
        int credentialType = CredentialTypeAsymmetric,
        WiseDeviceStaticSharedKeyMode staticMode = WiseDeviceStaticSharedKeyMode.ReferenceAliasString)
    {
        ArgumentNullException.ThrowIfNull(registration);
        return FromMaterial(registration.CreatePakeV2Material(identity, deviceIdSelf, credentialType), staticMode);
    }

    public JsonObject ProcessClientStepOne(JsonElement message)
    {
        EnsureState(StateBegin);
        try
        {
            EnsureObject(message, "client step one");
            EnsureNoError(message);
            RequireInt(message, "authForm", AuthForm);
            RequireInt(message, "step", StepClientOne);
            RequireInt(message, "authKeyAlgEncode", AlgEcc);
            RequireInt(message, "credentialType", credentialType);

            string peerUserId = ValidateId(RequireString(message, "userId"), "peer userId", 64);
            if (!string.Equals(peerUserId, userIdSelf, StringComparison.OrdinalIgnoreCase))
                throw new CryptographicException("Peer userId does not match the local account userId.");
            string peerDeviceId = UppercaseAsciiHex(ValidateId(RequireString(message, "deviceId"), "peer deviceId", 4096));
            string peerDevId = ValidateId(RequireString(message, "devId"), "peer devId", 4096);
            string peerPkInfo = RequireString(message, "authPkInfo");
            byte[] peerPkInfoSign = RequireHex(message, "authPkInfoSign", 256);

            if (!WiseDevicePkInfo.VerifySignature(peerPkInfo, peerPkInfoSign, serverPk))
                throw new CryptographicException("Peer pkInfo signature verification failed.");
            byte[] peerDevicePk = WiseDevicePkInfo.ReadDevicePk(peerPkInfo);
            if (!WiseDeviceP256.IsValidPublicKey(peerDevicePk))
                throw new CryptographicException("Peer devicePk is not a valid P-256 point.");

            byte[]? staticShared = null;
            byte[]? hkdfKey = null;
            byte[]? innerSecret = null;
            try
            {
                staticShared = identity.DeriveSharedSecretX(peerDevicePk);
                hkdfKey = staticMode == WiseDeviceStaticSharedKeyMode.DerivedSecret
                    ? (byte[])staticShared.Clone()
                    : Encoding.ASCII.GetBytes(SharedKeyAlias + "\0");
                byte[] generatedSalt = RandomNumberGenerator.GetBytes(16);
                innerSecret = HKDF.DeriveKey(
                    HashAlgorithmName.SHA256,
                    hkdfKey,
                    32,
                    generatedSalt,
                    Encoding.ASCII.GetBytes(BaseInfo));
                byte[] computedBasePoint = WiseDeviceP256.HashToPoint(innerSecret);
                byte[] generatedEphemeralPrivate = WiseDeviceP256.GeneratePrivateScalar();
                byte[] serverEpk = WiseDeviceP256.MultiplyBase(generatedEphemeralPrivate);

                userIdPeer = peerUserId;
                deviceIdPeer = peerDeviceId;
                devIdPeer = peerDevId;
                salt = generatedSalt;
                ephemeralPrivate = generatedEphemeralPrivate;
                epkSelf = serverEpk;
                basePoint = computedBasePoint;

                var data = new JsonObject
                {
                    ["authKeyAlgEncode"] = AlgEcc,
                    ["authPkInfo"] = pkInfoSelf,
                    ["authPkInfoSign"] = HexLower(pkInfoSignSelf),
                    ["epk"] = HexLower(serverEpk),
                    ["salt"] = HexLower(generatedSalt)
                };
                var output = new JsonObject
                {
                    ["userId"] = userIdSelf,
                    ["step"] = StepServerOne,
                    ["deviceId"] = deviceIdSelf,
                    ["authForm"] = AuthForm,
                    ["devId"] = devIdSelf,
                    ["data"] = data
                };
                state = StateAfterServerOne;
                return output;
            }
            finally
            {
                Zero(staticShared, hkdfKey, innerSecret);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public HiChainAccountPakeV2Result ProcessClientStepTwo(JsonElement message, out JsonObject serverStepTwoReply)
    {
        EnsureState(StateAfterServerOne);
        byte[]? tmpShared = null;
        byte[]? shared = null;
        byte[]? expectedClientProof = null;
        byte[]? serverProof = null;
        try
        {
            EnsureObject(message, "client step two");
            EnsureNoError(message);
            RequireInt(message, "authForm", AuthForm);
            RequireInt(message, "step", StepClientTwo);

            byte[] peerEpk = RequireHex(message, "epk", WiseDeviceP256.PublicKeySize);
            if (peerEpk.Length != WiseDeviceP256.PublicKeySize || !WiseDeviceP256.IsValidPublicKey(peerEpk))
                throw new CryptographicException("Peer ephemeral public key is invalid.");
            byte[] peerKcfData = RequireHex(message, "kcfData", 32);
            if (peerKcfData.Length != 32)
                throw new InvalidDataException("Client kcfData is not 32 bytes.");
            if (TryGetField(message, "deviceId", out JsonElement devElem) && devElem.ValueKind == JsonValueKind.String)
            {
                string stepTwoDeviceId = UppercaseAsciiHex(ValidateId(devElem.GetString() ?? string.Empty, "peer deviceId", 4096));
                if (!string.Equals(stepTwoDeviceId, deviceIdPeer, StringComparison.Ordinal))
                    throw new CryptographicException("Client deviceId changed during PAKE v2 exchange.");
            }

            tmpShared = WiseDeviceP256.AgreeX(ephemeralPrivate, peerEpk);
            byte[] idSelf = Encoding.UTF8.GetBytes(devIdSelf + deviceIdSelf);
            byte[] idPeer = Encoding.UTF8.GetBytes(devIdPeer + deviceIdPeer);
            byte[] clientEpkX = peerEpk.AsSpan(0, 32).ToArray();
            byte[] serverEpkX = epkSelf.AsSpan(0, 32).ToArray();
            byte[] sidSelf = SHA256.HashData(Concat(idSelf, serverEpkX));
            byte[] sidPeer = SHA256.HashData(Concat(idPeer, clientEpkX));
            byte[] sid = CompareBytes(sidSelf, sidPeer) >= 0
                ? Concat(sidSelf, sidPeer)
                : Concat(sidPeer, sidSelf);
            shared = SHA256.HashData(Concat(sid, tmpShared, Encoding.ASCII.GetBytes(SharedSecretFactor)));
            byte[] baseX = basePoint.AsSpan(0, 32).ToArray();
            expectedClientProof = SHA256.HashData(Concat([KcfClient], clientEpkX, serverEpkX, shared, baseX));
            if (!CryptographicOperations.FixedTimeEquals(expectedClientProof, peerKcfData))
                throw new CryptographicException("Client PAKE proof verification failed.");

            serverProof = SHA256.HashData(Concat([KcfServer], clientEpkX, serverEpkX, shared, baseX));
            byte[] sessionKey = HKDF.DeriveKey(
                HashAlgorithmName.SHA256,
                shared,
                32,
                salt,
                Encoding.ASCII.GetBytes(SessionKeyInfo));

            serverStepTwoReply = new JsonObject
            {
                ["authForm"] = AuthForm,
                ["step"] = StepServerTwo,
                ["data"] = new JsonObject
                {
                    ["kcfData"] = HexLower(serverProof)
                }
            };

            var result = new HiChainAccountPakeV2Result(
                sessionKey,
                userIdPeer,
                deviceIdSelf,
                devIdPeer,
                credentialType);
            state = StateDone;
            Zero(ephemeralPrivate, epkSelf, basePoint, salt);
            ephemeralPrivate = [];
            epkSelf = [];
            basePoint = [];
            salt = [];
            return result;
        }
        catch
        {
            Dispose();
            throw;
        }
        finally
        {
            Zero(tmpShared, shared, expectedClientProof, serverProof);
        }
    }

    public void Dispose()
    {
        if (state == StateDisposed)
            return;
        Zero(salt, ephemeralPrivate, epkSelf, basePoint);
        salt = [];
        ephemeralPrivate = [];
        epkSelf = [];
        basePoint = [];
        state = StateDisposed;
    }

    private void EnsureState(int expected)
    {
        if (state == StateDisposed)
            throw new ObjectDisposedException(nameof(HiChainAccountPakeV2Server));
        if (state != expected)
            throw new InvalidOperationException("Unexpected account PAKE v2 server state.");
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
