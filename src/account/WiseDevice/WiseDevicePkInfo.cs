using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HonorHardware.WiseDevice;

/// <summary>
/// Helpers for the cloud-issued pkInfo JSON object. The protocol verifies its ECDSA
/// signature over the raw compact JSON text, using a cloud serverPk key.
/// </summary>
public static class WiseDevicePkInfo
{
    public static string ToCompactJson(JsonNode? pkInfo)
    {
        return pkInfo switch
        {
            null => throw new InvalidDataException("pkInfo is missing."),
            JsonValue value when value.TryGetValue<string>(out string? text) && !string.IsNullOrWhiteSpace(text)
                => text,
            _ => pkInfo.ToJsonString()
        };
    }

    public static byte[] ReadDevicePk(string pkInfoJson)
    {
        if (string.IsNullOrWhiteSpace(pkInfoJson))
            throw new ArgumentException("pkInfo JSON is required.", nameof(pkInfoJson));

        using JsonDocument document = JsonDocument.Parse(pkInfoJson);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("pkInfo is not a JSON object.");
        string? devicePk = null;
        if (document.RootElement.TryGetProperty("devicePk", out JsonElement devicePkElement) &&
            devicePkElement.ValueKind == JsonValueKind.String)
        {
            devicePk = devicePkElement.GetString();
        }
        else if (document.RootElement.TryGetProperty("pubKey", out JsonElement pubKeyElement) &&
                 pubKeyElement.ValueKind == JsonValueKind.String)
        {
            devicePk = pubKeyElement.GetString();
        }
        if (string.IsNullOrWhiteSpace(devicePk))
            throw new InvalidDataException("pkInfo does not contain a string devicePk or pubKey.");
        byte[] key;
        try
        {
            key = Convert.FromHexString(devicePk);
        }
        catch (FormatException exception)
        {
            throw new InvalidDataException("pkInfo devicePk is not hexadecimal.", exception);
        }

        if (key.Length != WiseDeviceP256.PublicKeySize)
            throw new InvalidDataException("pkInfo devicePk is not a 64-byte P-256 X||Y public key.");
        return key;
    }

    public static bool VerifySignature(
        string pkInfoJson,
        ReadOnlySpan<byte> signature,
        ReadOnlySpan<byte> serverPk)
    {
        if (string.IsNullOrEmpty(pkInfoJson))
            return false;
        byte[] message = Encoding.UTF8.GetBytes(pkInfoJson);
        return WiseDeviceP256.VerifySignature(serverPk, message, signature);
    }
}
