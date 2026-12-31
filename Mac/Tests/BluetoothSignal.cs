using System.Threading.Channels;
using HwCommShare.Independent.Protocol;

// Independent phone application over the existing single-reader BR transport.
internal sealed class BluetoothSignal(SyntheticPeer br, TestRadio radio, bool data = false) : IApplicationByteSession, IDisposable
{
    private readonly short Local = (short)(data ? 19 : 17);
    private readonly byte[] key = RandomNumberGenerator.GetBytes(32);
    private readonly Channel<byte[]> incoming = Channel.CreateUnbounded<byte[]>();
    private AuthenticatedProxyProtocol.BusinessAssembler? assembler;
    private long outer = data ? 20001 : 10001;
    private int seq = 1;
    private short remote;
    public string SessionName => data ? SessionProbe.UserSession : SessionProbe.SignalSession;
    public ApplicationTransport Transport => ApplicationTransport.BrProxy;
    public int Mtu => AuthenticatedProxyProtocol.LocalApplicationMtu;
    internal bool HasReply => incoming.Reader.TryPeek(out _);

    internal bool Accepts(ConnectionFrame frame) => DeviceManagerProtocol.Parse(frame.Payload).ReceiverChannelId == Local;
    internal void Post(ConnectionFrame frame) => That(incoming.Writer.TryWrite(frame.Payload.ToArray()));

    private void Send(byte[] part)
    {
        That(radio.Incoming.Writer.TryWrite(new(13, outer, 3, part)));
        outer += 2;
    }
    internal async Task OpenAsync(CancellationToken token, bool repeated = false)
    {
        var identity = Guid.NewGuid().ToString("N");
        for (int i = 0; i < (repeated ? 2 : 1); i++)
        {
            if (i == 1)
            {
                // A different session on a live channel number must not get
                // the original session's acknowledgement or replace it.
                Send(AuthenticatedProxyProtocol.CreateHandshake(Local, Guid.NewGuid().ToString("N"), br.Own.SoftBusUuid,
                    "org.commshare.fixture", SessionName, SessionName, key, br.Key, br.Sequence, 100, 100,
                    AuthenticatedProxyProtocol.ByteBusinessType));
            }
            Send(AuthenticatedProxyProtocol.CreateHandshake(Local, identity, br.Own.SoftBusUuid, "org.commshare.fixture",
                SessionName, SessionName, key, br.Key, br.Sequence, 100, 100, AuthenticatedProxyProtocol.ByteBusinessType));
            var packet = DeviceManagerProtocol.Parse(await incoming.Reader.ReadAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(3), token));
            using var ack = AuthenticatedProxyProtocol.DecryptControl(packet, br.Key, br.Sequence);
            var id = AuthenticatedProxyProtocol.ValidateHandshakeAck(packet, ack.RootElement, Local, identity, br.Client.Identity.SoftBusUuid);
            if (i == 1)
                That(remote == id);
            remote = id;
        }
        assembler = new(Local, remote, key);
    }
    public Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        foreach (var part in AuthenticatedProxyProtocol.CreateBusinessFrames(Local, remote, key, seq, 0, data.Span))
            Send(part);
        seq += 2;
        return Task.CompletedTask;
    }
    public async Task<byte[]> ReceiveAsync(CancellationToken token)
    {
        while (true)
        {
            var packet = DeviceManagerProtocol.Parse(await incoming.Reader.ReadAsync(token));
            That(packet.Type == 0);
            if (assembler!.Accept(packet) is { } message)
            {
                That(message.Flags == 0);
                return message.Payload;
            }
        }
    }
    public void Dispose()
    {
        assembler?.Dispose();
        CryptographicOperations.ZeroMemory(key);
    }
}
