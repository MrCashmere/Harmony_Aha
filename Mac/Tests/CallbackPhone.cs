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
    internal BluetoothInitial? Initial { get; } = mode.StartsWith("open-br-", StringComparison.Ordinal)
        ? new BluetoothInitial(paired, radio, mode) : null;
    internal bool RetryOpen => mode == "br-retry";
    internal bool CrossedBluetooth => mode is "br-early-data" or "br-both-early" or "br-both-decline";
    internal bool Decline => mode is "decline" or "crossed-decline" or "br-both-decline" or "open-br-decline";
    internal bool ExpireUser => mode == "expire-user";
    internal bool CrossedInitial => mode == "crossed-initial";
    internal bool CloseAfterSignal => mode is "signal-close" or "br-signal-close";
    internal bool CrossedUser => mode is "crossed-user" or "crossed-br" or "crossed-decline" || ExpireUser;
    internal bool LateRefusal => mode is "late-refusal" or "late-br-refusal";
    internal bool UserFirst => mode == "user-first" || Silence?.Step == ChannelStep.Configuration;
    internal bool Hotspot => mode is "hotspot" or "open-br-status";
    internal bool CancelCallback => mode is "cancel-callback" or "open-br-cancel";
    internal bool InvalidConfig => mode == "bad-config";
    internal readonly record struct Expiry(ChannelStep Step, Fault Fault, int Seconds);
    internal Expiry? Silence => mode switch
    {
        "no-endpoint" => new(ChannelStep.Endpoint, Fault.ChannelOpenTimeout, 10),
        "no-initial" => new(ChannelStep.InitialReply, Fault.ChannelOpenTimeout, 60),
        "open-br-no-reply" => new(ChannelStep.InitialReply, Fault.ChannelOpenTimeout, 10),
        "no-return-close" or "silent-close" or "other-close" or "open-br-silent" or "open-br-verified-silent" =>
            new(ChannelStep.Signal, Fault.SignalTimeout, 25),
        "no-return" => new(ChannelStep.Signal, Fault.SignalTimeout, 30),
        "no-modem" => new(ChannelStep.Modem, Fault.MobileTimeout, 60),
        "no-service" => new(ChannelStep.Availability, Fault.MobileUnavailable, 60),
        "no-user" => new(ChannelStep.User, Fault.UserTimeout, 60),
        "no-config" => new(ChannelStep.Configuration, Fault.MobileTimeout, 45),
        "no-route" => new(ChannelStep.Route, Fault.RouteTimeout, 15),
        _ => null
    };
    internal bool PartialInitial => mode == "partial-initial";
    internal bool ResetBeforeReply => mode.StartsWith("open-br-reset-", StringComparison.Ordinal);
    internal bool Rejected => Force || Hotspot || LateRefusal || Decline || InvalidConfig || PartialInitial || OwnerChanged || ResetBeforeReply ||
        Silence != null || mode is "open-br-refuse" or "open-br-wrong" or "open-br-crossed-wrong" or "open-br-changed";
    internal bool Force => mode is "force" or "force-wifi";
    internal bool TwoUses => mode == "two-uses";
    internal bool Early => mode == "immediate";
    internal bool BeforeCloseAck => mode is "before-reuse" or "before-port" or "open-br-before-reuse";
    internal bool PhoneInitiated => mode.StartsWith("open-br-invite-", StringComparison.Ordinal);
    internal byte[]? EarlySetup { get; set; }
    internal bool SignalFirst => mode.StartsWith("open-br-signal-first", StringComparison.Ordinal);
    internal bool BeforeGroup => PhoneInitiated || SignalFirst;
    internal bool PortOnly => BeforeGroup || mode == "before-port";
    private int answers;
    internal async Task HoldCloseAck(CancellationToken token)
    {
        while (radio.Incoming.Reader.Count != 0)
            await Task.Delay(2, token);
        await Task.Delay(80, token);
        That(Volatile.Read(ref answers) == 0);
    }
    internal bool SelectFromLedger => mode is "ledger" or "ledger-reuse" or "ledger-no-bt-address";
    internal SyntheticPeer? CachedAuth => mode == "ledger-reuse" ? paired : null;

    // OH 7's lane manager reads the BR ledger. An already-authenticated
    // P2P link alone does not update these selection inputs.
    internal bool CanReturn()
    {
        var ledger = paired.ClientNode;
        return (ledger.GetProperty("STATIC_NET_CAP").GetInt32() & (1 << 3)) != 0 &&
            (ledger.GetProperty("NEW_CONN_CAP").GetInt32() & (1 << 3)) != 0 &&
            (ledger.GetProperty("TRANSPORT_PROTOCOL").GetInt32() & 4) != 0 &&
            (CachedAuth == null || (ledger.GetProperty("FEATURE").GetInt32() & (1 << 1)) != 0);
    }
    internal bool FollowupReuse => mode is "live-reuse-br" or "open-br-live-reuse-wifi";
    internal bool LiveInvitation => FollowupReuse || mode is "live-br" or "live-wifi" or "open-br-live-br" or "open-br-live-wifi";
    internal bool FreshEndpoint => mode is "open-br-fresh-br" or "open-br-fresh-wifi";
    internal bool OwnerReturn => LiveInvitation || mode is "owner-br" or "owner-wifi" or "open-br-owner-br" or "open-br-owner-wifi";
    internal int AuthPort { get; set; }
    internal bool LateMismatch => mode is "owner-late-wrong" or "open-br-owner-late-wrong";
    internal bool OwnerChanged => LateMismatch || mode is "owner-other-address" or "owner-other-mac";
    internal bool OwnerSilent => LateMismatch || mode is "owner-silent" or "owner-late";
    internal bool OwnerLate => mode == "owner-late";
    internal bool OwnerCancelled => mode == "owner-cancel";
    internal OwnerCheck ExpectedOwner => OwnerChanged ? OwnerCheck.Changed : OwnerSilent && !OwnerLate ? OwnerCheck.NoReply :
        mode == "owner-no-address" ? OwnerCheck.NoAddress : OwnerCheck.Confirmed;
    internal async Task OwnerReplyAsync(SyntheticPeer direct, NetworkStream stream, CancellationToken token)
    {
        async Task Reply(object content, long seq)
        {
            var packet = direct.ServerFrame(WifiDirectNegotiation.ConnectionDataType, 15,
                SoftBusSessionCipher.Encrypt(direct.Key, direct.Sequence, JsonSerializer.SerializeToUtf8Bytes(content)), seq);
            await P2pTcpAuthenticationServer.WriteAsync(stream, packet, token);
        }
        if (mode == "owner-no-address")
            await Reply(new { KEY_COMMAND_TYPE = 17 }, 401);
        await Reply(new
        {
            KEY_COMMAND_TYPE = 31, KEY_MAC = mode == "owner-other-mac" ? Base : Peer.ToUpperInvariant(),
            KEY_GC_IP = mode switch
            {
                "owner-other-address" or "owner-late-wrong" or "open-br-owner-late-wrong" => "192.168.49.9",
                "owner-no-address" => "", _ => Sample.OwnerIp.ToString()
            }
        }, 403);
    }
    internal bool Bluetooth => mode is "open-br-invite-br" or "darwin-br" or "force" or "query-br" or "owner-br" or "open-br-owner-br"
        or "live-br" or "open-br-live-br" or "open-br-fresh-br" or "live-reuse-br" || Early || BeforeCloseAck || TwoUses;
    internal bool Wifi => SignalFirst || mode is "open-br-invite-wifi" or "open-br-invite-both" or "reuse-wifi" or "force-wifi" or "query-wifi" or "owner-wifi" or "open-br-owner-wifi"
        or "live-wifi" or "open-br-live-wifi" or "open-br-fresh-wifi" or "open-br-live-reuse-wifi";
    internal bool Query => mode is "query-br" or "query-wifi";
    internal bool Close => OwnerReturn || SelectFromLedger || Force || TwoUses || Query || mode is "no-return-close" or "silent-close" or "other-close"
        or "slow-close" or "darwin-br" or "reuse-wifi";
    internal int DelayMs => mode == "slow-close" ? 6500 : mode == "slow-open" ? 13000 : 0;

    internal bool Accept(AuthenticationFrame response, JsonElement root)
    {
        if (response.Module != 16 && root.GetProperty("KEY_COMMAND_TYPE").GetInt32() is not (9 or 19 or 31))
            return false;
        Interlocked.Increment(ref answers);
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
        if (SelectFromLedger || OwnerReturn || mode == "silent-close")
        {
            // End the initial session without a status before returning to the
            // original listener. No second endpoint or V1 reuse request.
            await Task.Delay(mode == "silent-close" ? 650 : 740, token);
        }
        else if (mode == "other-close")
            await initial.SendAsync("test only"u8.ToArray(), token);
        else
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
        async Task<TcpDirectProtocol.EndpointReply> RequestPort()
        {
            long seq = FollowupReuse ? 1032 : 1024;
            await Send(16, seq, TcpDirectProtocol.CreateEndpointRequest(Sample.OwnerIp, remotePort, Client, 100), reuse.Token);
            var answer = await Read(reuse.Token);
            That(answer.Module == 16 && answer.Flag == 1 && answer.Sequence == seq);
            var endpoint = TcpDirectProtocol.ParseEndpointReply(Plain(answer), Client);
            That(endpoint.Uid == 501);
            return endpoint;
        }
        if (PortOnly)
            return await RequestPort();
        if (FreshEndpoint)
        {
            That(CanReturn());
            That((paired.ClientNode.GetProperty("FEATURE").GetInt32() & (1 << 1)) == 0);
        }
        if (Query)
        {
            await Send(15, 1020, JsonSerializer.SerializeToUtf8Bytes(new
                { KEY_COMMAND_TYPE = 30, KEY_INTERFACE_NAME = "p2p0" }), reuse.Token);
            var reply = await Read(reuse.Token);
            That(reply.Module == 15 && reply.Flag == 0);
            var iface = WifiDirectNegotiation.ParseInterfaceResponse(Plain(reply));
            That(iface.Mac == Local.ToUpperInvariant() && iface.Ip == Client.ToString());
            That(iface.Mac == paired.ClientNode.GetProperty("P2P_MAC_ADDR").GetString()!.ToUpperInvariant());
        }
        if (OwnerReturn)
        {
            var request = OwnerRequest();
            if (LiveInvitation)
            {
                // Model an owner addressing the station actually associated
                // with its group, not the client's earlier Wi-Fi network.
                That(direct.ClientNode.GetProperty("P2P_MAC_ADDR").ValueEquals(TestStation.Active.Mac));
                That(direct.LinkHandshake.GetProperty("KEY_MAC").ValueEquals(TestStation.Active.Mac));
                request["KEY_GC_MAC"] = TestStation.Active.Mac;
            }
            request["KEY_GO_PORT"] = AuthPort;
            request["KEY_GROUP_CONFIG"] = request["KEY_GROUP_CONFIG"]!.ToString()[..^1] + "0";
            // An obsolete address has to be ignored, without aborting the
            // current authenticated connection or accepting an update.
            request["KEY_GC_IP"] = "192.168.49.33";
            await Send(15, 1019, JsonSerializer.SerializeToUtf8Bytes(request), reuse.Token);
            request["KEY_GC_IP"] = Client.ToString();
            await Send(15, 1022, JsonSerializer.SerializeToUtf8Bytes(request), reuse.Token);
        }
        else
            await Send(15, 1022, Link(12), reuse.Token);
        var retained = await Read(reuse.Token);
        That(retained.Module == 15 && retained.Flag == 0);
        var ack = SyntheticPeer.Read(Plain(retained));
        That(ack.GetProperty("KEY_COMMAND_TYPE").GetInt32() == (OwnerReturn ? 9 : 19) && ack.GetProperty("KEY_RESULT").GetInt32() == 0);
        if (OwnerReturn)
        {
            That(ack.GetProperty("KEY_CONTENT_TYPE").GetInt32() == 3 && ack.GetProperty("KEY_IP").ValueEquals(Client.ToString()));
            That(ack.GetProperty("KEY_GC_IP").ValueEquals(Client.ToString()) && !ack.TryGetProperty("KEY_GROUP_CONFIG", out _));
        }
        That(ack.GetProperty("KEY_MAC").ValueEquals(LiveInvitation ? TestStation.Active.Mac : Local));

        if (FollowupReuse)
        {
            await Send(15, 1028, JsonSerializer.SerializeToUtf8Bytes(new
                { KEY_COMMAND_TYPE = 30, KEY_INTERFACE_NAME = "p2p0" }), reuse.Token);
            var query = await Read(reuse.Token);
            That(query.Module == 15 && query.Flag == 0);
            var current = WifiDirectNegotiation.ParseInterfaceResponse(Plain(query));
            await Send(15, 1030, Link(12), reuse.Token);
            var answer = await Read(reuse.Token);
            That(answer.Module == 15 && answer.Flag == 0);
            var reuseReply = SyntheticPeer.Read(Plain(answer));
            That(reuseReply.GetProperty("KEY_COMMAND_TYPE").GetInt32() == 19 && reuseReply.GetProperty("KEY_RESULT").GetInt32() == 0);
            That(reuseReply.GetProperty("KEY_MAC").ValueEquals(TestStation.Active.Mac));
            That(current.Mac == TestStation.Active.Mac.ToUpperInvariant() && current.Ip == Client.ToString());
        }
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

        var endpoint = await RequestPort();
        // V1 KEY_COMMAND_TYPE = 32 (force), 5 (release).
        await Send(15, 1034, Link(Force ? 32 : 5), token);
        if (TwoUses || FollowupReuse)
            await Send(15, 1036, Link(5), token);
        return endpoint;
    }
}
