using System.Buffers.Binary;
using System.Security.Cryptography;
using Windows.Devices.Bluetooth;

namespace HmsDiscovery;

internal readonly record struct Endpoint(ulong Address, BluetoothAddressType Type);

// These are broadcast hints only. Never authorize a transfer or pairing with them.
internal sealed class AccountHints
{
    private sealed class Evidence
    {
        public bool Matched, ShareMatched, Conflict;
        public ulong Device, Summary;
    }

    private static readonly byte[] Anonymous = SHA256.HashData("0"u8);
    private readonly Dictionary<Endpoint, Evidence> seen = [];
    private int reports;
    internal int ObservationStamp => reports + seen.Count;

    internal void Add(Endpoint id, ReadOnlySpan<byte> data, ReadOnlySpan<byte> digest)
    {
        if (id.Address is 0 or >= 0xffffffffffff || digest.Length != 32 ||
            digest[..2] is [0, 0] || digest[..2].SequenceEqual(Anonymous.AsSpan(0, 2))) return;
        ulong device = 0, summary = 0;
        int length, offset;
        // FE35 0E, summary TLV 0/6 followed by account TLV 1/7.
        if (data.Length == 24 && data[0] == 0x0e && data[9] == 6 && data[16] == 0x27)
        {
            summary = BinaryPrimitives.ReadUInt64BigEndian(data[10..]) >> 16;
            if (summary is 0 or 0xffffffffffff) return;
            length = 7;
            offset = 17;
        }
        // Companion announcement carries the full eight-byte device hint, no account.
        else if (data.Length == 13 && data is [0x2f, 3, _, 3, ..])
        {
            device = BinaryPrimitives.ReadUInt64BigEndian(data[4..]);
            length = offset = 0;
        }
        else if (data.Length is 22 or 25 && data is [0xee, 0xfd, 6, 5, 0xa9, ..] &&
            data[9] == 0x10 && data[13] == 0x0e)
        {
            device = BinaryPrimitives.ReadUInt64BigEndian(data[14..]);
            length = 2;
            offset = 5;
        }
        else return;
        if (!seen.TryGetValue(id, out var item))
        {
            if (seen.Count >= 256) return;
            seen.Add(id, item = new());
        }
        if (device != 0)
        {
            item.Conflict |= item.Device != 0 && item.Device != device;
            item.Device = device;
        }
        if (summary != 0)
        {
            item.Conflict |= item.Summary != 0 && item.Summary != summary;
            item.Summary = summary;
        }
        if (length > 0)
        {
            bool match = data.Slice(offset, length).SequenceEqual(digest[..length]);
            item.Conflict |= !match;
            item.Matched |= match;
            item.ShareMatched |= match && length == 7;
            if (match) reports++;
        }
    }

    internal AccountMatches Resolve()
    {
        var result = new AccountMatches { ReportCount = reports };
        var conflicts = new HashSet<ulong>();
        foreach (var (id, e) in seen)
        {
            if (e.Conflict || (e.Device != 0 && e.Summary != 0 && e.Device >> 16 != e.Summary))
            {
                result.Rejected.Add(id.Address);
                if (e.Device != 0) conflicts.Add(e.Device);
            }
        }
        foreach (var (id, e) in seen)
        {
            if (conflicts.Contains(e.Device)) result.Rejected.Add(id.Address);
        }
        foreach (var (id, e) in seen)
        {
            if (!e.Matched || result.Rejected.Contains(id.Address)) continue;
            result.Observed.Add(id);
            if (e.Device is not (0 or ulong.MaxValue) && e.Device >> 16 != 0)
            {
                result.Devices[id] = e.Device;
                if (e.ShareMatched && e.Device >> 16 == e.Summary) result.Linkable.Add(id);
            }
        }
        return result;
    }
}

public sealed class AccountMatches
{
    internal readonly HashSet<Endpoint> Observed = [];
    internal readonly HashSet<Endpoint> Linkable = [];
    internal readonly HashSet<ulong> Rejected = [];
    internal readonly Dictionary<Endpoint, ulong> Devices = [];
    internal readonly HashSet<ulong> Classic = [];
    internal readonly HashSet<ulong> RelatedLe = [];
    public int ReportCount { get; internal set; }
    public int AddressCount => Observed.Count;
    public int PairedPhoneCount => Classic.Count;
    public bool IsPairedPhone(ulong address) => Classic.Contains(address);
    public bool IsCandidate(ulong address, BluetoothAddressType type) =>
        !Rejected.Contains(address) && (Observed.Contains(new(address, type)) || RelatedLe.Contains(address));
}
