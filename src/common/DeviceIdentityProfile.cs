using System.IO;
using System.Text.Json;

namespace HonorHardware.Identity;

/// <summary>
/// Optional identity overlay for the clean-room components. It does not modify the OS,
/// registry, SMBIOS, Huawei components or the cryptographic identities. It only changes
/// the fields these components read/publish (display, BLE/SoftBus name, cloud deviceModel).
///
/// Enable with either:
///   %ProgramData%\HonorHardware\device-profile.json
/// or the HONORHARDWARE_DEVICE_PROFILE environment variable pointing at a JSON file.
/// Set the environment variable to "off"/"none" to disable a machine-wide file.
/// </summary>
public sealed record DeviceIdentityProfile(
    string? Name,
    string? Manufacturer,
    string? Model,
    string? Family,
    string? Sku,
    string? MarketingName,
    string? ProductId,
    string? DeviceType,
    byte? ProductType)
{
    public const string EnvironmentVariable = "HONORHARDWARE_DEVICE_PROFILE";

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "HonorHardware",
        "device-profile.json");

    public static DeviceIdentityProfile? Load()
    {
        string? configured = Environment.GetEnvironmentVariable(EnvironmentVariable);
        string path;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            if (configured.Equals("none", StringComparison.OrdinalIgnoreCase) ||
                configured.Equals("off", StringComparison.OrdinalIgnoreCase))
                return null;
            path = Path.GetFullPath(configured);
            if (!File.Exists(path))
                throw new FileNotFoundException("Device identity profile was not found.", path);
        }
        else
        {
            path = DefaultPath;
            if (!File.Exists(path))
                return null;
        }

        var info = new FileInfo(path);
        if (info.Length > 64 * 1024)
            throw new InvalidDataException("Device identity profile is too large.");

        using var document = JsonDocument.Parse(File.ReadAllBytes(path),
            new JsonDocumentOptions { MaxDepth = 8 });
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Device identity profile must be a JSON object.");

        var profile = new DeviceIdentityProfile(
            GetString(root, "name"),
            GetString(root, "manufacturer"),
            GetString(root, "model"),
            GetString(root, "family"),
            GetString(root, "sku"),
            GetString(root, "marketingName"),
            GetString(root, "productId"),
            GetString(root, "deviceType"),
            GetByte(root, "productType"));

        if (profile is
            {
                Name: null, Manufacturer: null, Model: null, Family: null, Sku: null,
                MarketingName: null, ProductId: null, DeviceType: null, ProductType: null
            })
            throw new InvalidDataException("Device identity profile is empty.");

        return profile;
    }

    private static JsonElement? Find(JsonElement root, string name)
    {
        foreach (JsonProperty property in root.EnumerateObject())
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                return property.Value;
        return null;
    }

    private static string? GetString(JsonElement root, string name)
    {
        JsonElement? value = Find(root, name);
        if (value is null || value.Value.ValueKind == JsonValueKind.Null) return null;
        if (value.Value.ValueKind != JsonValueKind.String)
            throw new InvalidDataException($"Device identity profile field '{name}' must be a string.");
        string? text = value.Value.GetString();
        if (string.IsNullOrWhiteSpace(text)) return null;
        string result = text.Trim();
        if (result.IndexOf('\0') >= 0)
            throw new InvalidDataException($"Device identity profile field '{name}' contains NUL.");
        return result;
    }

    private static byte? GetByte(JsonElement root, string name)
    {
        JsonElement? value = Find(root, name);
        if (value is null || value.Value.ValueKind == JsonValueKind.Null) return null;
        if (value.Value.ValueKind != JsonValueKind.Number || !value.Value.TryGetByte(out byte result))
            throw new InvalidDataException($"Device identity profile field '{name}' must be an integer from 0 to 255.");
        return result;
    }
}
