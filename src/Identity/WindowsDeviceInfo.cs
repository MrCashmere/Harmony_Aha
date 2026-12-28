using System.Net;
using System.Net.Sockets;
using System.Security;
using System.Text;
using Microsoft.Win32;
using HonorHardware.Identity;

namespace HwCommShare.Independent;

public sealed record WindowsDeviceInfo(string Name, string? Manufacturer, string? Model, string? Family, string? Sku)
{
    public string? MarketingName { get; init; }
    public string? ProductId { get; init; }
    public string? DeviceType { get; init; }
    public byte? ProductType { get; init; }

    public static WindowsDeviceInfo Read()
    {
        DeviceIdentityProfile? profile = DeviceIdentityProfile.Load();
        string name = string.IsNullOrWhiteSpace(profile?.Name) ? ComputerName() : profile!.Name!;
        WindowsDeviceInfo raw;
        try
        {
            using var firmware = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
            raw = new(name, ReadValue(firmware, "SystemManufacturer"), ReadValue(firmware, "SystemProductName"),
                ReadValue(firmware, "SystemFamily"), ReadValue(firmware, "SystemSKU"));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException)
        {
            raw = new(name, null, null, null, null);
        }

        if (profile is null) return raw;
        return raw with
        {
            Name = profile.Name ?? raw.Name,
            Manufacturer = profile.Manufacturer ?? raw.Manufacturer,
            Model = profile.Model ?? raw.Model,
            Family = profile.Family ?? raw.Family,
            Sku = profile.Sku ?? raw.Sku,
            MarketingName = profile.MarketingName,
            ProductId = profile.ProductId,
            DeviceType = profile.DeviceType,
            ProductType = profile.ProductType
        };
    }

    /// <summary>Name published in advertisements and pairing frames; may be overridden by the profile.</summary>
    public static string AdvertisedName()
    {
        DeviceIdentityProfile? profile = DeviceIdentityProfile.Load();
        return string.IsNullOrWhiteSpace(profile?.Name) ? ComputerName() : profile!.Name!;
    }

    // The NetBIOS name may be uppercased or truncated. Use the display casing that Windows
    // also supplies to its wireless display receiver, without a DNS suffix or a user name.
    public static string ComputerName()
    {
        try
        {
            string host = Dns.GetHostName();
            if (!string.IsNullOrWhiteSpace(host) && !host.Contains('.')) return host;
        }
        catch (SocketException) { }
        return Environment.MachineName;
    }

    // The wire field is a 128-byte UTF-8 buffer including its trailing NUL.
    public static string ProtocolName(string? name)
    {
        var result = new StringBuilder();
        int bytes = 0;
        foreach (Rune rune in (name ?? "").Trim().EnumerateRunes())
        {
            if (Rune.IsControl(rune)) continue;
            if (bytes + rune.Utf8SequenceLength > 127) break;
            result.Append(rune);
            bytes += rune.Utf8SequenceLength;
        }
        return result.Length == 0 ? "Windows PC" : result.ToString();
    }

    private static string? ReadValue(RegistryKey? key, string name)
    {
        string? value = (key?.GetValue(name) as string)?.Trim();
        return string.IsNullOrWhiteSpace(value) ||
            value.Equals("To Be Filled By O.E.M.", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("Default string", StringComparison.OrdinalIgnoreCase) ? null : value;
    }
}
