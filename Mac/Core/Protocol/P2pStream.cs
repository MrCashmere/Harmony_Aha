using System.Security.Cryptography;

namespace HwCommShare.Independent;
/// <summary>Borrowed authenticated state, invalidated when its continuation exits; never log or retain the key.</summary>
public sealed class P2pAuthenticatedContext : IDisposable
{
    private bool active = true;
    private readonly ReadOnlyMemory<byte> key;
    internal P2pAuthenticatedContext(Stream stream, ReadOnlyMemory<byte> key, long authSequence, P2pAuthRole localRole, long nextSequence, System.Net.IPAddress peerAddress, string? peerMac = null)
    {
        if (!P2pAuthSequence.IsOwn(localRole, nextSequence))
            throw new ArgumentException("Next sequence does not belong to the authenticated local role.");
        Stream = stream;
        this.key = key;
        AuthSequence = authSequence;
        LocalRole = localRole;
        NextOuterSequence = nextSequence;
        PeerAddress = peerAddress;
        PeerP2pMac = peerMac;
    }
    public Stream Stream
    {
        get;
    }
    public ReadOnlyMemory<byte> Key => active ? key : throw new ObjectDisposedException(nameof(P2pAuthenticatedContext));
    public long AuthSequence
    {
        get;
    }
    public P2pAuthRole LocalRole
    {
        get;
    }
    public long NextOuterSequence
    {
        get;
    }
    public System.Net.IPAddress PeerAddress
    {
        get;
    }
    internal string? PeerP2pMac
    {
        get;
    }
    public void Dispose() => active = false;
}

/// <summary>Normal AUTH_LINK_TYPE_P2P: ConnPktHead(module14) + AuthDataHead, not ordinary Wi-Fi SocketPkt auth.</summary>
public static class P2pTcpAuthenticationServer
{
    public const int MaximumFrameBytes = 65536;
    public static async Task<ConnectionFrame> ReadAsync(Stream stream, CancellationToken token)
    {
        byte[] header = new byte[24];
        await stream.ReadExactlyAsync(header, token);
        int length = SoftBusFrames.ReadConnectionLength(header);
        if (length <= 0 || length > MaximumFrameBytes)
            throw new InvalidDataException("Invalid P2P TCP payload length.");
        byte[] packet = new byte[24 + length];
        header.CopyTo(packet, 0);
        await stream.ReadExactlyAsync(packet.AsMemory(24), token);
        return SoftBusFrames.DecodeConnection(packet);
    }
    public static async Task WriteAsync(Stream stream, ConnectionFrame frame, CancellationToken token)
    {
        if (frame.Payload.Length > MaximumFrameBytes)
            throw new InvalidDataException("P2P TCP payload exceeds limit.");
        byte[] bytes = SoftBusFrames.Encode(frame);
        try
        {
            await stream.WriteAsync(bytes, token);
            await stream.FlushAsync(token);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}
