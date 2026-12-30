using System.Text.Json;
using HwCommShare.Independent;

namespace CommShare.Desktop;

internal static class CommShareSettings
{
    private static string SettingsPath => Path.Combine(ProductStorage.Root, "settings.json");

    internal static AutoConnectMode ConnectionMode => ReadMode(ProductStorage.ReadJson(SettingsPath));

    internal static AutoConnectMode ReadMode(JsonElement? json)
    {
        if (json is { ValueKind: JsonValueKind.Object } root)
        {
            if (root.TryGetProperty("autoConnectWhenOffline", out var offline) && offline.ValueKind == JsonValueKind.True)
                return AutoConnectMode.Offline;
            if (root.TryGetProperty("autoConnectSameAccount", out var account) && account.ValueKind == JsonValueKind.False)
                return AutoConnectMode.Off;
        }
        return AutoConnectMode.SameAccount;
    }

    internal static bool TrySetMode(AutoConnectMode mode)
    {
        try
        {
            ProductStorage.WriteJson(SettingsPath, new
            {
                autoConnectSameAccount = mode == AutoConnectMode.SameAccount,
                autoConnectWhenOffline = mode == AutoConnectMode.Offline
            });
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}
