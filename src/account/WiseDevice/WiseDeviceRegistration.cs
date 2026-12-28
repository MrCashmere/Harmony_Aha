using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HonorHardware.WiseDevice;

/// <summary>
/// The clean-room device registration result. Credential is the local credential sent to
/// /activate; Root is the server response containing credentialInfo and the device's
/// post-activation HiChain material. The whole object is secret and must be persisted
/// with the current-user DPAPI store.
/// </summary>
public sealed class WiseDeviceRegistration
{
    internal WiseDeviceRegistration(
        string uniqueId,
        string devId,
        JsonObject credential,
        JsonObject root)
    {
        UniqueId = uniqueId;
        DevId = devId;
        Credential = credential;
        Root = root;
        CredentialInfo = root["credentialInfo"] as JsonObject
            ?? throw new InvalidDataException("WiseDevice activate response has no credentialInfo object.");
        PkInfo = PickNode(CredentialInfo, root, "pkInfo");
        PkInfoSignature = PickNode(CredentialInfo, root, "pkInfoSignature");
        ServerPk = PickNode(CredentialInfo, root, "serverPk");
        ServerPkSignature = PickNode(CredentialInfo, root, "serverPkSignature");
        ServerPkSigningCert = PickNode(CredentialInfo, root, "serverPkSigningCert");
        Secret = PickNode(root, CredentialInfo, "secret");
    }

    public string UniqueId { get; }
    public string DevId { get; }
    public JsonObject Credential { get; }
    public JsonObject Root { get; }
    public JsonObject CredentialInfo { get; }
    public JsonNode? PkInfo { get; }
    public JsonNode? PkInfoSignature { get; }
    public JsonNode? ServerPk { get; }
    public JsonNode? ServerPkSignature { get; }
    public JsonNode? ServerPkSigningCert { get; }
    public JsonNode? Secret { get; }

    public static WiseDeviceRegistration FromActivationResponse(
        JsonObject response,
        string uniqueId,
        string fallbackDevId,
        JsonObject submittedCredential)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(submittedCredential);
        if (string.IsNullOrWhiteSpace(uniqueId))
            throw new ArgumentException("UniqueId is required.", nameof(uniqueId));

        string devId = ReadString(response, "devId") ?? fallbackDevId;
        if (string.IsNullOrWhiteSpace(devId))
            throw new InvalidDataException("WiseDevice activate response has no devId.");

        if (response["credentialInfo"] is not JsonObject credentialInfo)
            throw new InvalidDataException("WiseDevice activate response did not contain a credentialInfo object.");
        bool hasCredential = HasValue(credentialInfo["credential"]);
        bool hasPkInfo = HasValue(credentialInfo["pkInfo"]) || HasValue(response["pkInfo"]);
        if (!hasCredential && !hasPkInfo)
            throw new InvalidDataException(
                "WiseDevice activate response did not contain credentialInfo.credential or pkInfo.");

        return new WiseDeviceRegistration(
            uniqueId,
            devId,
            submittedCredential,
            response);
    }

    /// <summary>
    /// Builds the inputs required by the authForm=1 PAKE v2 client. DevIdSelf is the
    /// deviceId from the cloud-issued pkInfo (the authId used to bind the serverPk
    /// alias); DeviceIdSelf is the local SoftBus UDID supplied by the caller.
    /// </summary>
    public WiseDevicePakeV2Material CreatePakeV2Material(
        WiseDeviceIdentity identity,
        string deviceIdSelf,
        int credentialType = HiChainAccountPakeV2Client.CredentialTypeAsymmetric)
    {
        ArgumentNullException.ThrowIfNull(identity);
        if (string.IsNullOrWhiteSpace(deviceIdSelf) || deviceIdSelf.Contains('\0'))
            throw new ArgumentException("DeviceIdSelf is required and must not contain NUL.", nameof(deviceIdSelf));
        if (Encoding.UTF8.GetByteCount(deviceIdSelf) > 4096)
            throw new ArgumentException("DeviceIdSelf is too long.", nameof(deviceIdSelf));
        if (credentialType <= 0)
            throw new ArgumentOutOfRangeException(nameof(credentialType));

        string pkInfoJson = WiseDevicePkInfo.ToCompactJson(PkInfo);
        byte[] pkInfoSignature = ReadHexNode(PkInfoSignature, "pkInfoSignature");
        byte[] serverPk = ResolveServerPk(pkInfoJson, pkInfoSignature);

        byte[] devicePk = WiseDevicePkInfo.ReadDevicePk(pkInfoJson);
        if (!CryptographicOperations.FixedTimeEquals(devicePk, identity.PublicKey))
            throw new InvalidDataException("The cloud pkInfo does not contain the local P-256 public key.");

        using JsonDocument document = JsonDocument.Parse(pkInfoJson);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("The cloud pkInfo is not a JSON object.");
        string userId = ReadPkInfoString(document.RootElement, "userId");
        string devId = ReadPkInfoString(document.RootElement, "deviceId");
        if (string.IsNullOrWhiteSpace(userId) || userId.Contains('\0'))
            throw new InvalidDataException("The cloud pkInfo has no usable userId.");
        if (string.IsNullOrWhiteSpace(devId) || devId.Contains('\0'))
            throw new InvalidDataException("The cloud pkInfo has no usable deviceId.");

        return new WiseDevicePakeV2Material(
            identity,
            userId,
            deviceIdSelf,
            devId,
            pkInfoJson,
            pkInfoSignature,
            serverPk,
            credentialType);
    }

    private static string? ReadString(JsonObject root, string name)
    {
        if (root[name] is JsonValue value && value.TryGetValue<string>(out string? text) &&
            !string.IsNullOrWhiteSpace(text))
            return text;
        return null;
    }

    private static string ReadPkInfoString(JsonElement root, string name)
    {
        if (root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String)
        {
            string? text = value.GetString();
            if (!string.IsNullOrWhiteSpace(text))
                return text;
        }
        throw new InvalidDataException($"The cloud pkInfo does not contain a non-empty {name}.");
    }

    private byte[] ResolveServerPk(string pkInfoJson, ReadOnlySpan<byte> pkInfoSignature)
    {
        if (ServerPk is null)
            throw new InvalidDataException("The activation response has no serverPk.");
        string serverPkText = WiseDevicePkInfo.ToCompactJson(ServerPk);
        byte[]? legacyServerPk = TryHex(serverPkText);
        if (legacyServerPk is not null)
        {
            if (!WiseDeviceP256.IsValidPublicKey(legacyServerPk) ||
                !WiseDevicePkInfo.VerifySignature(pkInfoJson, pkInfoSignature, legacyServerPk))
                throw new InvalidDataException(
                    "The activation response serverPk is not a valid signing key for pkInfoSignature.");
            return legacyServerPk;
        }

        VerifyServerPkEnvelopeSignature(serverPkText);
        using JsonDocument document = JsonDocument.Parse(serverPkText);
        foreach (string circle in new[] { "reeCirclePk", "teeCirclePk" })
        {
            if (!document.RootElement.TryGetProperty(circle, out JsonElement keys) ||
                keys.ValueKind != JsonValueKind.Array)
                continue;
            foreach (JsonElement item in keys.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object ||
                    !item.TryGetProperty("pubKey", out JsonElement pubKeyElement) ||
                    pubKeyElement.ValueKind != JsonValueKind.String)
                    continue;
                byte[]? key = TryHex(pubKeyElement.GetString());
                if (key is null || !WiseDeviceP256.IsValidPublicKey(key))
                    continue;
                if (WiseDevicePkInfo.VerifySignature(pkInfoJson, pkInfoSignature, key))
                    return key;
            }
        }
        throw new InvalidDataException(
            "The activation response serverPk does not contain a key that verifies pkInfoSignature.");
    }

    public WiseDeviceCertVerificationResult? VerifyServerPkCertificate(
        DateTimeOffset? utcNow = null,
        IReadOnlyCollection<string>? pinnedRootSha256Thumbprints = null)
    {
        if (ServerPk is null || ServerPkSignature is null || ServerPkSigningCert is null)
            return null;
        string serverPkText = WiseDevicePkInfo.ToCompactJson(ServerPk);
        byte[] signature = ReadHexNode(ServerPkSignature, "serverPkSignature");
        string certificatePem = ReadStringNode(ServerPkSigningCert, "serverPkSigningCert");
        return WiseDeviceCertVerifier.Verify(serverPkText, signature, certificatePem, utcNow, pinnedRootSha256Thumbprints);
    }

    private void VerifyServerPkEnvelopeSignature(string serverPkText)
    {
        if (ServerPkSignature is null && ServerPkSigningCert is null)
            return;
        if (ServerPkSignature is null || ServerPkSigningCert is null)
            throw new InvalidDataException(
                "The activation response serverPk signature and signing certificate must be present together.");
        byte[] signature = ReadHexNode(ServerPkSignature, "serverPkSignature");
        string certificatePem = ReadStringNode(ServerPkSigningCert, "serverPkSigningCert");
        WiseDeviceCertVerificationResult certResult = WiseDeviceCertVerifier.Verify(serverPkText, signature, certificatePem);
        if (!certResult.SignatureValid)
            throw new InvalidDataException("The activation response serverPk signature is invalid.");
        if (!certResult.DigitalSignatureAllowed)
            throw new InvalidDataException("The activation serverPk signing certificate does not allow digital signatures.");
        if (!certResult.ChainSelfConsistent)
            throw new InvalidDataException("The activation serverPk signing certificate chain is inconsistent.");
    }

    private static string ReadStringNode(JsonNode? node, string name)
    {
        if (node is JsonValue value && value.TryGetValue<string>(out string? text) &&
            !string.IsNullOrWhiteSpace(text))
            return text;
        throw new InvalidDataException($"The activation response has no usable {name}.");
    }

    private static byte[]? TryHex(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        try
        {
            return Convert.FromHexString(text);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static byte[] ReadHexNode(JsonNode? node, string name)
    {
        if (node is JsonValue value && value.TryGetValue<string>(out string? text) &&
            !string.IsNullOrWhiteSpace(text))
        {
            try
            {
                return Convert.FromHexString(text);
            }
            catch (FormatException exception)
            {
                throw new InvalidDataException($"The activation response {name} is not hexadecimal.", exception);
            }
        }
        throw new InvalidDataException($"The activation response has no usable {name}.");
    }

    private static bool HasValue(JsonNode? node)
    {
        return node switch
        {
            null => false,
            JsonValue value => value.TryGetValue<string>(out string? text)
                ? !string.IsNullOrWhiteSpace(text)
                : true,
            JsonObject obj => obj.Count > 0,
            JsonArray array => array.Count > 0,
            _ => true
        };
    }

    private static JsonNode? PickNode(JsonObject primary, JsonObject fallback, string name)
    {
        if (primary[name] is JsonNode node)
            return node.DeepClone();
        return fallback[name]?.DeepClone();
    }
}
