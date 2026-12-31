using System.Net.Sockets;
using System.Threading.Channels;
using static GroupTests;

// The synthetic phone keeps its first BR link, optionally reuses the same
// P2P group over BR, and learns the TCP listener from the actual reply.
internal sealed class CallbackPhone(SyntheticPeer paired, TestRadio radio, string mode, BluetoothSignal? proxy, BluetoothSignal? data)
{
    private readonly Channel<AuthenticationFrame> replies = Channel.CreateUnbounded<AuthenticationFrame>();
    internal BluetoothSignal? Proxy => proxy;
    internal BluetoothSignal? Data => data;
    internal bool RetryOpen => mode == "br-retry";
    internal bool CrossedBluetooth => mode is "br-early-data" or "br-both-early" or "br-both-decline";
    internal bool Decline => mode is "decline" or "crossed-decline" or "br-both-decline";
    internal bool ExpireUser => mode == "expire-user";
    internal bool CrossedInitial => mode == "crossed-initial";
    internal bool CrossedUser => mode is "crossed-user" or "crossed-br" or "crossed-decline" || ExpireUser;
    internal bool LateRefusal => mode is "late-refusal" or "late-br-refusal";
    internal bool UserFirst => mode == "user-first" || Silence?.Step == ChannelStep.Configuration;
    internal bool Hotspot => mode == "hotspot";
    internal bool CancelCallback => mode == "cancel-callback";
    internal bool InvalidConfig => mode == "bad-config";
    internal readonly record struct Expiry(ChannelStep Step, Fault Fault, int Seconds);
    internal Expiry? Silence => mode switch
    {
        "no-endpoint" => new(ChannelStep.Endpoint, Fault.ChannelOpenTimeout, 10),
        "no-initial" => new(ChannelStep.InitialReply, Fault.ChannelOpenTimeout, 60),
        "no-return-close" => new(ChannelStep.Signal, Fault.SignalTimeout, 25),
        "no-return" => new(ChannelStep.Signal, Fault.SignalTimeout, 30),
        "no-modem" => new(ChannelStep.Modem, Fault.MobileTimeout, 60),
        "no-service" => new(ChannelStep.Availability, Fault.MobileUnavailable, 60),
        "no-user" => new(ChannelStep.User, Fault.UserTimeout, 60),
        "no-config" => new(ChannelStep.Configuration, Fault.MobileTimeout, 45),
        "no-route" => new(ChannelStep.Route, Fault.RouteTimeout, 15),
        _ => null
    };
    internal bool Rejected => Force || Hotspot || LateRefusal || Decline || InvalidConfig || Silence != null;
    internal bool Force => mode is "force" or "force-wifi";
    internal bool TwoUses => mode == "two-uses";
    internal bool Early => mode == "immediate";
    internal bool Bluetooth => mode is "darwin-br" or "force" || Early || TwoUses;
    internal bool Wifi => mode is "reuse-wifi" or "force-wifi";
    internal bool Close => Force || TwoUses || mode is "no-return-close" or "slow-close" or "darwin-br" or "reuse-wifi";
    internal int DelayMs => mode == "slow-close" ? 6500 : mode == "slow-open" ? 13000 : 0;

    internal bool Accept(AuthenticationFrame response, JsonElement root)
    {
        if (response.Module != 16 && root.GetProperty("KEY_COMMAND_TYPE").GetInt32() != 19)
            return false;
        That(Bluetooth && replies.Writer.TryWrite(response with { Payload = response.Payload.ToArray() }));
        return true;
    }

    internal static Task InitialStatus(DirectByteSession initial, bool denied, CancellationToken token)
    {
        byte[] status = new byte[38];
        status[16] = 18;
        status[20] = 2;
        status[22] = 1;
        if (denied)
            status[24] = 2;
        return initial.SendAsync(status, token);
    }

    internal async Task<TcpDirectProtocol.EndpointReply> PrepareAsync(
        SyntheticPeer direct, NetworkStream stream, TcpDirectProtocol.EndpointReply original,
        int remotePort, TcpClient first, DirectByteSession initial, CancellationToken token)
    {
        if (!Hotspot && !CancelCallback && !Close && DelayMs == 0)
            return original;
        await InitialStatus(initial, Hotspot, token);
        if (Close)
            first.Client.Shutdown(SocketShutdown.Send);
        if (DelayMs != 0)
            await Task.Delay(DelayMs, token);
        if (!Bluetooth && !Wifi)
            return original;

        return await NegotiateAsync(direct, stream, remotePort, token);
    }

    internal async Task<TcpDirectProtocol.EndpointReply> NegotiateAsync(
        SyntheticPeer direct, NetworkStream stream, int remotePort, CancellationToken token)
    {
        var peer = Bluetooth ? paired : direct;
        async Task Send(int module, long seq, byte[] json, CancellationToken ct)
        {
            var frame = peer.ServerFrame(WifiDirectNegotiation.ConnectionDataType, module,
                SoftBusSessionCipher.Encrypt(peer.Key, peer.Sequence, json), seq);
            if (Bluetooth)
                That(radio.Incoming.Writer.TryWrite(frame));
            else
                await P2pTcpAuthenticationServer.WriteAsync(stream, frame, ct);
        }
        async Task<AuthenticationFrame> Read(CancellationToken ct) =>
            Bluetooth ? await replies.Reader.ReadAsync(ct) :
            SoftBusFrames.DecodeAuthentication((await P2pTcpAuthenticationServer.ReadAsync(stream, ct)).Payload);
        byte[] Link(int type) => JsonSerializer.SerializeToUtf8Bytes(new { KEY_COMMAND_TYPE = type, KEY_MAC = Peer });
        byte[] Plain(AuthenticationFrame frame)
        {
            That(frame.DataType == WifiDirectNegotiation.ConnectionDataType);
            return SoftBusSessionCipher.Decrypt(peer.Key, peer.Sequence, frame.Payload);
        }

        using var reuse = CancellationTokenSource.CreateLinkedTokenSource(token);
        reuse.CancelAfter(TimeSpan.FromSeconds(2));
        await Send(15, 1022, Link(12), reuse.Token);
        var retained = await Read(reuse.Token);
        That(retained.Module == 15 && retained.Flag == 0);
        var ack = SyntheticPeer.Read(Plain(retained));
        That(ack.GetProperty("KEY_COMMAND_TYPE").GetInt32() == 19 && ack.GetProperty("KEY_RESULT").GetInt32() == 0);
        That(ack.GetProperty("KEY_MAC").GetString() == Local && Local != TestStation.Active.Mac);

        if (TwoUses)
        {
            // A second application can retain the same group on the other
            // authenticated transport. Each normal release drops one use.
            var frame = direct.ServerFrame(WifiDirectNegotiation.ConnectionDataType, 15,
                SoftBusSessionCipher.Encrypt(direct.Key, direct.Sequence, Link(12)), 1032);
            await P2pTcpAuthenticationServer.WriteAsync(stream, frame, token);
            var other = SoftBusFrames.DecodeAuthentication((await P2pTcpAuthenticationServer.ReadAsync(stream, token)).Payload);
            var second = SyntheticPeer.Read(SoftBusSessionCipher.Decrypt(direct.Key, direct.Sequence, other.Payload));
            That(second.GetProperty("KEY_COMMAND_TYPE").GetInt32() == 19 && second.GetProperty("KEY_MAC").GetString() == Local);
        }

        await Send(16, 1024, TcpDirectProtocol.CreateEndpointRequest(Sample.OwnerIp, remotePort, Client, 100), token);
        var answer = await Read(token);
        That(answer.Module == 16 && answer.Flag == 1 && answer.Sequence == 1024);
        var endpoint = TcpDirectProtocol.ParseEndpointReply(Plain(answer), Client);
        That(endpoint.Uid == 501);
        // V1 KEY_COMMAND_TYPE = 32 (force), 5 (release).
        await Send(15, 1026, Link(Force ? 32 : 5), token);
        if (TwoUses)
            await Send(15, 1028, Link(5), token);
        return endpoint;
    }
}
