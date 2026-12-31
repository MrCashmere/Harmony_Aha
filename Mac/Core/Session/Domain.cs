using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HwCommShare.Independent;

namespace CommShare.Mac;

internal enum Phase
{
    Loading, Ready, Searching, ListingPaired, OpeningRadio, WaitingForInquiry, LinkingRadio, QueryingService,
    TargetingService, OpeningRfcomm, RadioReady, ConfirmPhone, EnterPin, PairProof, VerifyPairing,
    Preflight, AuthorizeAhead, Authenticate, QueryGroup, AskGroup, Joining, Addressing, WaitingAddress,
    AuthorizeAddress, ApplyAddress, ConfirmAddress, LinkAuthentication,
    OpenChannel, RequestMobile, AuthorizeRoute, ConfigureRoute, VerifyInternet,
    Online, LinkOnly, Restoring, Stopped, Failed
}

internal enum Fault
{
    None, Internal, NativeUnavailable, Keychain, BadProfile, RadioPermission, RadioOff,
    Discovery, RadioLink, RadioLinkTimeout, Service, ServiceTimeout, RadioOpen, ChannelTimeout,
    RadioLost, RadioBusy, PairRefused, PairExpired, PairValidation,
    PeerIdentity, AdditionalProof, Authentication, AuthenticationTimeout, PeerAuthVersion, Certificate,
    PeerRejected, NodeCompression, NodeValidation, AuthRuntime, Location, LocalNetwork,
    WifiOff, WifiIdentity, WrongNetwork, GroupTimeout, GroupRejected, GroupInvalid, GroupBusy,
    Scan, NetworkMissing, NetworkMismatch, Associate, LinkLost, GroupClosed, GroupChanged, NetworkChanged,
    WifiUnconfirmed, WifiDetached, HelperExited, AddressLost, DhcpTimeout, AdminTimeout, AddressConflict,
    AdminDenied, AddressSetup, TcpUnreachable, LinkAuthentication, DataChannel, MobileDeclined,
    ChannelOpenTimeout, SignalTimeout, SignalProfile, UserTimeout, MobileUnavailable,
    MobileTimeout, MobileConfiguration, RouteDenied, RouteTimeout, OtherRoute, RouteUnreadable, RouteBlocked, RouteMissing, RouteSetup, Dns, Https,
    Restore, AutomaticSuspended
}

[JsonConverter(typeof(JsonStringEnumConverter<AuthStep>))]
internal enum AuthStep { Identity, Capabilities, Challenge, Proof, NodeInfo, CloseAck, Verified }

[JsonConverter(typeof(JsonStringEnumConverter<AuthLink>))]
internal enum AuthLink { Bluetooth, WiFi }

// This is the complete allow-list for authentication diagnostics. Never include raw fields,
// identities, account/device hashes, certificate material, keys or protocol messages here.
internal readonly record struct AuthDetails(AuthLink Link, AuthStep Step, int? PeerVersion = null,
    int? SoftBusVersion = null, bool? CertificateRequested = null, bool? SupportsCompression = null,
    bool? NodeCompressed = null);

[JsonConverter(typeof(JsonStringEnumConverter<RouteTarget>))]
internal enum RouteTarget { Default, Internet, Phone, Dns, Website }

[JsonConverter(typeof(JsonStringEnumConverter<RouteState>))]
internal enum RouteState
{
    Missing, Direct, ViaPhone, Tunnel, OtherInterface, OtherGateway, OtherSource,
    Blocked, Denied, Timeout, NoInterface, Unreadable, HostUnreachable, NetworkUnreachable
}

// Only expose what was being checked and the outcome. Never export command
// lines, stdout, stderr, IP addresses, interface names or route table contents.
internal readonly record struct RouteDetails(RouteTarget Target, RouteState State)
{
    internal ShareException Failure(Fault fault) => new(fault, route: this);
}

internal sealed class ShareException(Fault fault, int? peerCode = null, Exception? inner = null, int? nativeStatus = null,
    RouteDetails? route = null, ChannelDetails? channel = null)
    : Exception(fault.ToString(), inner)
{
    internal Fault Fault { get; } = fault;
    internal int? PeerCode { get; } = peerCode;
    internal int? NativeStatus { get; } = nativeStatus;
    internal RouteDetails? Route { get; } = route;
    internal ChannelDetails? Channel { get; } = channel;
}

[JsonConverter(typeof(JsonStringEnumConverter<AddressSource>))]
internal enum AddressSource { Proposed, Dhcp, Temporary }

// Timing, mode and result only. No interface identifiers, SSIDs, addresses or shell output.
internal readonly record struct AddressDetails(bool DhcpRequested, bool HasProposal, bool Preauthorized,
    long ElapsedMs, AddressSource? Source = null);

internal readonly record struct ProgressInfo(Phase Phase, Fault Fault = Fault.None, int? PeerCode = null,
    bool CanUsePhoneDns = false, int? NativeStatus = null, AuthDetails? Auth = null, AddressDetails? Address = null,
    RouteDetails? Route = null, ChannelDetails? Channel = null)
{
    internal string? NativeCode => NativeStatus is int status ? $"0x{status:X8}" : null;
}
internal readonly record struct Traffic(long Received, long Sent);
internal interface IFeedback
{
    LinkTrace? Trace => null;
    void Report(ProgressInfo change);
    void Traffic(Traffic counters);
    Task<byte[]> EnterPinAsync(CancellationToken token);
}

internal sealed record Phone(string Address, string Name, bool SystemPaired = false)
{
    public override string ToString() => Name;
    internal static string? Normalize(string? value)
    {
        string? s = value?.Trim().Replace('-', ':').ToUpperInvariant();
        if (s is null || s.Length != 17 || s.Split(':').Any(x => x.Length != 2 || !x.All(char.IsAsciiHexDigit)) ||
            s is "00:00:00:00:00:00" or "FF:FF:FF:FF:FF:FF" or "02:00:00:00:00:00")
            return null;
        return s;
    }
    internal static string SafeName(string? value)
    {
        StringBuilder result = new();
        foreach (var rune in (value ?? "").EnumerateRunes())
        {
            if (result.Length >= 63)
                break;
            if (!Rune.IsControl(rune) && Rune.GetUnicodeCategory(rune) != System.Globalization.UnicodeCategory.Format)
                result.Append(rune);
        }
        var name = result.ToString().Trim();
        return name.Length == 0 ? "未命名设备" : name;
    }
    internal string Display => $"{Name}  ·  {Address[^5..]}";
}

internal sealed record PairProfile(Phone Device, LocalIdentity Identity, IndependentBinding Binding, bool Automatic = false) : IDisposable
{
    public override string ToString() => nameof(PairProfile);
    public void Dispose() => Binding?.Dispose();
    internal void Validate()
    {
        if (Device is null || string.IsNullOrWhiteSpace(Device.Address) || Phone.Normalize(Device.Address) != Device.Address ||
            Phone.SafeName(Device.Name) != Device.Name || Identity is null || Identity.Version != 1 ||
            Identity.CreatedUtc == default || !Guid.TryParseExact(Identity.Uuid, "D", out _) ||
            Binding is null || Identity.DeviceId != Binding.OwnDeviceId)
            throw new InvalidDataException("Incomplete stored pairing.");
        IndependentBindingStore.ValidateBinding(Binding);
    }
}
internal sealed record StationRecovery(string Iface, string Original, string OriginalBssid, string Target, string Bssid)
{
    public override string ToString() => nameof(StationRecovery);
    internal void Validate()
    {
        if (!WifiFacts.ValidInterface(Iface) || !WifiFacts.ValidSsid(Target) || !WifiFacts.ValidMac(Bssid) ||
            (Original == "" ? OriginalBssid != "" : !WifiFacts.ValidSsid(Original) || !WifiFacts.ValidMac(OriginalBssid)))
            throw new InvalidDataException("Invalid previous association.");
    }
}

internal enum Slot
{
    Profile, Recovery
}
internal interface ISecretStore
{
    byte[]? Read(Slot slot);
    void Save(Slot slot, byte[] bytes);
    void Delete(Slot slot);
}
internal sealed class Registry(ISecretStore secrets)
{
    private static readonly JsonSerializerOptions Strict = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 8,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true
    };
    internal PairProfile? ReadProfile() => Read<PairProfile>(Slot.Profile, x => x.Validate());
    internal void SaveProfile(PairProfile profile)
    {
        profile.Validate();
        Save(Slot.Profile, profile);
    }
    internal void Forget() => secrets.Delete(Slot.Profile);
    internal StationRecovery? ReadRecovery() => Read<StationRecovery>(Slot.Recovery, x => x.Validate());
    internal void SaveRecovery(StationRecovery recovery)
    {
        recovery.Validate();
        Save(Slot.Recovery, recovery);
    }
    internal void Restored() => secrets.Delete(Slot.Recovery);
    private T? Read<T>(Slot slot, Action<T> validate) where T : class
    {
        var bytes = secrets.Read(slot);
        if (bytes is null)
            return null;
        T? record = null;
        try
        {
            if (bytes.Length is < 2 or > 16384)
                throw new InvalidDataException();
            record = JsonSerializer.Deserialize<T>(bytes, Strict) ?? throw new InvalidDataException();
            validate(record);
            return record;
        }
        catch (Exception e) when (e is InvalidDataException or JsonException or ArgumentException)
        {
            (record as IDisposable)?.Dispose();
            throw new ShareException(slot == Slot.Profile ? Fault.BadProfile : Fault.Restore);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
    private void Save<T>(Slot slot, T value)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(value, Strict);
        try
        {
            if (bytes.Length > 16384)
                throw new ShareException(Fault.Keychain);
            secrets.Save(slot, bytes);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}

internal enum DiscoveryMode { Nearby, SystemPaired }
internal interface IRadio
{
    Task<IReadOnlyList<Phone>> DiscoverAsync(DiscoveryMode mode, Action<Phone> found, CancellationToken token);
    Task<IRfcommTransport> ConnectAsync(Phone phone, CancellationToken token, IFeedback? feedback = null);
}
internal static class WifiFacts
{
    internal static bool ValidMac(string? s) => s != null && Phone.Normalize(s) != null && !s.Contains('-') &&
        s.Length == 17 && (Convert.ToByte(s[..2], 16) & 1) == 0;
    internal static bool ValidSsid(string? ssid) => !string.IsNullOrEmpty(ssid) &&
        Encoding.UTF8.GetByteCount(ssid) <= 32 && !ssid.Any(char.IsControl);
    internal static bool ValidInterface(string? name) => name is { Length: >= 3 and <= 6 } &&
        name.StartsWith("en", StringComparison.Ordinal) && name[2..].All(char.IsAsciiDigit);
    internal static bool PrivateHost(IPAddress address)
    {
        var a = address.GetAddressBytes();
        return a.Length == 4 && a[3] is not (0 or 255) &&
            (a[0] == 10 || a[0] == 172 && a[1] is >= 16 and <= 31 || a[0] == 192 && a[1] == 168);
    }
    internal static bool SameSubnet(IPAddress a, IPAddress b) => PrivateHost(a) && PrivateHost(b) &&
        a.GetAddressBytes().AsSpan(0, 3).SequenceEqual(b.GetAddressBytes().AsSpan(0, 3));
    internal static bool Same(string a, string b) => StringComparer.OrdinalIgnoreCase.Equals(a, b);
}
