using System.Text.Json;
using HwCommShare.Independent;

namespace CommShare.Desktop;

internal static class CommShareSettings
{
    private static string SettingsPath => Path.Combine(ProductStorage.Root, "settings.json");

    internal static bool AutoConnectSameAccount
    {
        get
        {
            var json = ProductStorage.ReadJson(SettingsPath);
            if (json is { ValueKind: JsonValueKind.Object } root &&
                root.TryGetProperty("autoConnectSameAccount", out var flag) &&
                flag.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                return flag.GetBoolean();
            }
            return true;
        }
        set
        {
            try
            {
                Directory.CreateDirectory(ProductStorage.Root);
                ProductStorage.WriteJson(SettingsPath, new { autoConnectSameAccount = value });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
