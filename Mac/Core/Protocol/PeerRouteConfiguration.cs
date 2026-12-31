using System.Buffers.Binary;
using System.Net;
using System.Text;

namespace HwCommShare.Independent;

/// <summary>Actual assigned source on the live owned P2P interface, not the cellular address reported by RIL.</summary>
public sealed class AssignedSharingSource
{
    internal AssignedSharingSource(string name, IPAddress address, int index)
    {
        if (index <= 0 || string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Live station required.");
        TcpDirectProtocol.ValidateAddress(address);
        InterfaceName = name;
        Address = address;
        InterfaceIndex = index;
    }

    public string InterfaceName
    {
        get;
    }
    public IPAddress Address
    {
        get;
    }
    public int InterfaceIndex
    {
        get;
    }
}
public static class PeerRouteConfiguration
{
    public sealed record Reply(int CallbackArgument, int Result)
    {
        public bool Accepted => Result == 0;
    }
    public static byte[] CreateRequest(IPAddress actualAssignedSource)
    {
        TcpDirectProtocol.ValidateAddress(actualAssignedSource);
        byte[] bytes = new byte[344];
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(12), 4);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16), 324);
        var p = bytes.AsSpan(20);
        BinaryPrimitives.WriteUInt16LittleEndian(p[2..], 5502);
        string text = actualAssignedSource.ToString();
        BinaryPrimitives.WriteInt32LittleEndian(p[268..], text.Length);
        Encoding.ASCII.GetBytes("rmnet0", p.Slice(272, 20));
        Encoding.ASCII.GetBytes(text, p.Slice(292, 30));
        return bytes;
    }
    public static Reply ParseReply(ReadOnlySpan<byte> message, string expectedLocalNetworkId)
    {
        if (expectedLocalNetworkId.Length != 64 || !expectedLocalNetworkId.All(char.IsAsciiHexDigit))
            throw new ArgumentException("A full local LNN network ID is required.");
        if (message.Length != 94 || BinaryPrimitives.ReadInt32LittleEndian(message[12..]) != 3 || BinaryPrimitives.ReadInt32LittleEndian(message[16..]) != 74 || BinaryPrimitives.ReadUInt16LittleEndian(message[20..]) != 1)
            throw new InvalidDataException("Invalid compact IPv4 route reply.");
        var p = message[20..];
        if (p[65] != 0 || Encoding.ASCII.GetString(p.Slice(2, 63)) != expectedLocalNetworkId[..63])
            throw new InvalidDataException("Route reply is not for the current owned LNN context.");
        return new(BinaryPrimitives.ReadInt32LittleEndian(p[66..]), BinaryPrimitives.ReadInt32LittleEndian(p[70..]));
    }
}
public interface ISharedNetworkControl
{
    DataCallSetup.Response? Configuration
    {
        get;
    }
    Task<DataCallSetup.Response> WaitForConfigurationAsync(CancellationToken token);
    Task<PeerRouteConfiguration.Reply> ConfigurePeerRouteAsync(AssignedSharingSource source, CancellationToken token);
}
