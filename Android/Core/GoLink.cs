using System.Net;
using System.Net.Sockets;

namespace HwCommShare.Independent;

public sealed class ShareError(string code, int? phoneCode = null) : IOException(code)
{
    public string Code { get; } = code;
    public int? PhoneCode { get; } = phoneCode;
}

/// <summary>Live Android group, after matching WifiP2pGroup with the kernel interface.</summary>
public sealed class GoLink
{
    public string Interface { get; }
    public int Index { get; }
    public IPAddress Address { get; }
    public int Prefix { get; }
    internal string Mac { get; }
    internal string Ssid { get; }
    internal string Password { get; }
    internal int Frequency { get; }
    private readonly Func<bool> alive;

    public GoLink(string device, int index, IPAddress local, int prefix, string mac, string ssid,
        string password, int frequency, Func<bool> alive)
    {
        if (!IsInterface(device) || index <= 0 || !IsMac(mac) || prefix is < 16 or > 30 ||
            !IsPrivate(local) || !Usable(local, prefix) || !ssid.StartsWith("DIRECT-", StringComparison.Ordinal) ||
            ssid.Length is < 9 or > 32 || password.Length is < 8 or > 63 ||
            ssid.Concat(password).Any(c => c < ' ' || c > '~') ||
            frequency is not (>= 2412 and <= 2484 or >= 5000 and <= 5885))
            throw new ShareError("group-config");
        Interface = device;
        Index = index;
        Address = local;
        Prefix = prefix;
        Mac = mac.ToLowerInvariant();
        Ssid = ssid;
        Password = password;
        Frequency = frequency;
        this.alive = alive;
    }

    public static bool IsInterface(string name) => name.Length is >= 3 and <= 15 &&
        char.IsAsciiLetter(name[0]) && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

    public static bool IsMac(string mac) => mac.Length == 17 && mac.Split(':') is { Length: 6 } parts &&
        parts.All(p => p.Length == 2 && p.All(char.IsAsciiHexDigit)) &&
        (Convert.ToByte(parts[0], 16) & 1) == 0 && mac is not ("00:00:00:00:00:00" or "02:00:00:00:00:00");

    public static bool IsDeviceAddress(string mac) => mac.Length == 17 && mac.Split(':') is { Length: 6 } parts &&
        parts.All(p => p.Length == 2 && p.All(char.IsAsciiHexDigit)) &&
        mac.ToUpperInvariant() is not ("00:00:00:00:00:00" or "02:00:00:00:00:00" or "FF:FF:FF:FF:FF:FF");

    private static bool IsPrivate(IPAddress address) => address.GetAddressBytes() is
        [10, _, _, _] or [172, >= 16 and <= 31, _, _] or [192, 168, _, _];
    private static uint Number(IPAddress a) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(a.GetAddressBytes());
    private static bool Usable(IPAddress a, int prefix)
    {
        uint mask = uint.MaxValue >> prefix;
        uint host = Number(a) & mask;
        return host != 0 && host != mask;
    }

    public bool SameLink(IPAddress a) => a.AddressFamily == AddressFamily.InterNetwork &&
        (Number(Address) ^ Number(a)) >> (32 - Prefix) == 0;

    public bool IsPeer(IPAddress a) => !Address.Equals(a) && SameLink(a) && Usable(a, Prefix);
    internal bool Alive() => alive();

    internal AssignedSharingSource Source()
    {
        if (!Alive()) throw new ShareError("group-lost");
        return new AndroidSource(Address, Index);
    }

    private sealed class AndroidSource(IPAddress address, int index)
        : AssignedSharingSource(Guid.Empty, address, index);
}

/// <summary>Only constructed after the authenticated phone has acknowledged the GO source route.</summary>
public sealed class MobilePath
{
    public GoLink Link { get; }
    public IPAddress Phone { get; }
    public IReadOnlyList<IPAddress> Dns { get; }

    internal MobilePath(GoLink link, IPAddress phone, string servers)
    {
        if (!link.IsPeer(phone) || !link.Alive()) throw new ShareError("peer-address");
        var dns = new List<IPAddress>();
        foreach (var s in servers.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!IPAddress.TryParse(s, out var ip) || ip.ToString() != s || ip.AddressFamily != AddressFamily.InterNetwork ||
                ip.GetAddressBytes()[0] is 0 or 127 or >= 224 || ip.IsIPv6LinkLocal ||
                ip.GetAddressBytes() is [169, 254, _, _] or [192, 0, 2, _] || link.SameLink(ip))
                throw new ShareError("invalid-dns");
            if (!dns.Contains(ip) && dns.Count < 3) dns.Add(ip);
        }
        if (dns.Count == 0) throw new ShareError("invalid-dns");
        Link = link;
        Phone = phone;
        Dns = dns.AsReadOnly();
    }
}
