global using WindowsDeviceInfo = HwCommShare.Independent.MacDeviceInfo;
using System.Text;
using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace HwCommShare.Independent;

public sealed record LocalIdentity(int Version, string DeviceId, string Uuid, DateTimeOffset CreatedUtc)
{
    // SoftBus UUID is a 64-character identifier, not a 36-character RFC4122 GUID.
    // Derive our own stable wire identity independently of the Bluetooth hardware address.
    [JsonIgnore]
    public string SoftBusUuid => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
        "HwCommShare.Independent/SoftBus-UUID/v1\0" + DeviceId + "\0" + Uuid))).ToLowerInvariant();
}

public sealed record IndependentBinding(
    int Version,
    string Protocol,
    string GroupId,
    string GroupName,
    string GroupOwner,
    string OwnDeviceId,
    byte[] OwnEd25519Seed,
    byte[] OwnPublicKey,
    byte[] PeerAuthId,
    byte[] PeerPublicKey,
    int PeerUserType,
    string PeerConnDeviceId,
    DateTimeOffset CreatedUtc) : IDisposable
{
    public void Dispose() => CryptographicOperations.ZeroMemory(OwnEd25519Seed);
    public override string ToString() => nameof(IndependentBinding);
}


internal static class IndependentBindingStore
{
    public const string SupportedProtocol = "HiChain-DL-SPEKE-v1";
    public const string EcSpekeProtocol = "HiChain-EC-SPEKE-v1";
    internal static void ValidateBinding(IndependentBinding binding)
    {
        ValidateOwnDeviceId(binding.OwnDeviceId);
        if (binding.Version != 1 || (binding.Protocol != SupportedProtocol && binding.Protocol != EcSpekeProtocol) ||
            !ValidText(binding.GroupId) || !ValidText(binding.GroupName) || !ValidText(binding.GroupOwner) ||
            !ValidText(binding.PeerConnDeviceId) || binding.OwnEd25519Seed is not { Length: 32 } ||
            binding.OwnPublicKey is not { Length: 32 } || binding.PeerPublicKey is not { Length: 32 } ||
            binding.PeerAuthId is null || binding.PeerAuthId.Length is < 1 or > 512 ||
            binding.PeerUserType < 0 || binding.CreatedUtc == default || binding.CreatedUtc.Offset != TimeSpan.Zero)
            throw new InvalidDataException("Binding metadata, protocol or key lengths are invalid.");
    }

    private static bool ValidText(string value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 512 && !value.Contains('\0');

    internal static void ValidateOwnDeviceId(string value)
    {
        if (value is null || value.Length != 64 || value.Any(c => !char.IsAsciiHexDigitUpper(c)))
            throw new InvalidDataException("Own device identity is invalid.");
    }
}

internal static class MacDeviceInfo
{
    internal static string AdvertisedName() => Environment.MachineName.Split('.')[0];
    public static string ProtocolName(string? name)
    {
        var result = new StringBuilder();
        int bytes = 0;
        foreach (Rune rune in (name ?? "").Trim().EnumerateRunes())
        {
            if (Rune.IsControl(rune))
                continue;
            if (bytes + rune.Utf8SequenceLength > 127)
                break;
            result.Append(rune);
            bytes += rune.Utf8SequenceLength;
        }
        return result.Length == 0 ? "Mac" : result.ToString();
    }
}
