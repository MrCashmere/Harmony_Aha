using System.Buffers.Binary;
using System.Net;
using System.Text;

namespace HwCommShare.Independent;

internal static class DnsWire
{
    public sealed record DnsResult(IReadOnlyList<IPAddress> Addresses);
    public static byte[] CreateDnsQuery(string hostname, ushort id)
    {
        if (hostname.Length is < 1 or > 253 || hostname.Split('.').Any(x => x.Length is < 1 or > 63 || x.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')))
            throw new ArgumentException("Canonical ASCII DNS host required.");
        using var bytes = new MemoryStream();
        byte[] header = new byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(header, id);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(2), 0x100);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(4), 1);
        bytes.Write(header);
        foreach (string label in hostname.Split('.'))
        {
            bytes.WriteByte((byte)label.Length);
            bytes.Write(Encoding.ASCII.GetBytes(label));
        }
        bytes.Write(new byte[] { 0, 0, 1, 0, 1 });
        return bytes.ToArray();
    }
    private static int SkipName(ReadOnlySpan<byte> bytes, int offset)
    {
        for (int n = 0; n < 128; n++)
        {
            if (offset >= bytes.Length)
                throw new InvalidDataException("Truncated DNS name.");
            int size = bytes[offset++];
            if (size == 0)
                return offset;
            if ((size & 0xC0) == 0xC0)
            {
                if (offset >= bytes.Length)
                    throw new InvalidDataException("Truncated DNS pointer.");
                return offset + 1;
            }
            if (size > 63 || offset + size > bytes.Length)
                throw new InvalidDataException("Invalid DNS label.");
            offset += size;
        }
        throw new InvalidDataException("DNS name limit exceeded.");
    }
    public static DnsResult ParseDns(ReadOnlySpan<byte> response, ushort id)
    {
        if (response.Length < 12 || BinaryPrimitives.ReadUInt16BigEndian(response) != id)
            throw new InvalidDataException("DNS transaction mismatch.");
        int flags = BinaryPrimitives.ReadUInt16BigEndian(response[2..]);
        if ((flags & 0xF800) != 0x8000 || (flags & 0x020F) != 0)
            throw new InvalidDataException("DNS error or truncated response.");
        if (BinaryPrimitives.ReadUInt16BigEndian(response[4..]) != 1)
            throw new InvalidDataException("Unexpected DNS question count.");
        int count = BinaryPrimitives.ReadUInt16BigEndian(response[6..]);
        if (count is < 1 or > 64)
            throw new InvalidDataException("Unexpected DNS answer count.");
        int offset = SkipName(response, 12) + 4;
        if (offset > response.Length)
            throw new InvalidDataException("Truncated DNS question.");
        var addresses = new List<IPAddress>();
        for (int i = 0; i < count; i++)
        {
            offset = SkipName(response, offset);
            if (offset + 10 > response.Length)
                throw new InvalidDataException("Truncated DNS answer.");
            int type = BinaryPrimitives.ReadUInt16BigEndian(response[offset..]), cls = BinaryPrimitives.ReadUInt16BigEndian(response[(offset + 2)..]), size = BinaryPrimitives.ReadUInt16BigEndian(response[(offset + 8)..]);
            offset += 10;
            if (offset + size > response.Length)
                throw new InvalidDataException("DNS record length exceeds response.");
            if (type == 1 && cls == 1 && size == 4)
            {
                var ip = new IPAddress(response.Slice(offset, 4));
                TcpDirectProtocol.ValidateAddress(ip);
                addresses.Add(ip);
            }
            offset += size;
        }
        if (addresses.Count == 0)
            throw new InvalidDataException("DNS response contained no usable IPv4 answer.");
        return new(addresses.Distinct().ToArray());
    }
}
