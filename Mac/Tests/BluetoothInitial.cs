using System.Threading.Channels;
using HwCommShare.Independent.Protocol;

// Synthetic phone end of the normal Bluetooth auto session. Signal and user
// are separate sessions. No reply is permitted until the initial ACK.
internal sealed class BluetoothInitial(SyntheticPeer peer, TestRadio radio, string mode)
{
    private const short Local = 21;
    private readonly Channel<DeviceManagerProtocol.Packet> packets = Channel.CreateUnbounded<DeviceManagerProtocol.Packet>();
    private long outer = 30001;
    internal int Opens { get; private set; }
    internal int Resets { get; private set; }
    internal bool Crossed => mode is "open-br-early" or "open-br-crossed-wrong";
    private bool ChangedStation => mode is "open-br-live-br" or "open-br-live-wifi" or "open-br-fresh-br" or "open-br-fresh-wifi"
        or "open-br-verified-silent" or "open-br-live-reuse-wifi";
    internal bool NoStatus => ChangedStation || mode.StartsWith("open-br-signal-first", StringComparison.Ordinal) || mode.StartsWith("open-br-invite-", StringComparison.Ordinal) ||
        mode is "open-br-no-status" or "open-br-silent" or "open-br-owner-br" or "open-br-owner-wifi";
    internal bool Closes => NoStatus || mode is "open-br-wifi" or "open-br-early" or "open-br-late-ack";

    internal bool Post(ConnectionFrame frame)
    {
        var packet = DeviceManagerProtocol.Parse(frame.Payload);
        if (packet.Type == 1) Opens++;
        else if (packet.ReceiverChannelId != Local) return false;
        if (packet.Type == 3) Resets++;
        That(packets.Writer.TryWrite(packet));
        return true;
    }

    private void Send(byte[] body)
    {
        That(radio.Incoming.Writer.TryWrite(new(13, outer, 3, body)));
        outer += 2;
    }

    internal async Task<bool> OpenAsync(BluetoothSignal? signal, CancellationTokenSource stop, CancellationToken token)
    {
        var request = await packets.Reader.ReadAsync(token);
        using var json = AuthenticatedProxyProtocol.DecryptControl(request, peer.Key, peer.Sequence);
        var received = AuthenticatedProxyProtocol.ParseIncomingHandshake(request, json.RootElement,
            peer.Client.Identity.SoftBusUuid, SessionProbe.AutoSession);
        try
        {
            That(received.SourceSession == SessionProbe.AutoSession && received.BusinessType == 2);
            That(request.SenderChannelId is >= 1 and < 32766 && request.ReceiverChannelId == -1);
            That(json.RootElement.GetProperty("UID").GetInt32() == 501);
            if (mode == "open-br-cancel")
            {
                stop.Cancel();
                return false;
            }
            if (mode is "open-br-no-reply" or "open-br-owner-late-wrong")
                return false;
            if (mode is "open-br-redacted" or "open-br-inner")
            {
                // A system control open on the same BR link does not belong
                // to the application. Only the known peer can set a flag.
                string device = mode == "open-br-inner" ? peer.Own.SoftBusUuid : new string('0', 64);
                byte[] body = JsonSerializer.SerializeToUtf8Bytes(new { TYPE = 3, DEVICE_ID = device });
                Send([0x11, 0x11, 0, 91, 255, 255, 0, 0, .. SoftBusSessionCipher.Encrypt(peer.Key, peer.Sequence, [.. body, 0])]);
            }
            using var earlyLife = CancellationTokenSource.CreateLinkedTokenSource(token);
            var early = Crossed ? signal!.OpenAsync(earlyLife.Token) : null;
            if (early != null)
            {
                await Task.Delay(65, token);
                That(!signal!.HasReply && !early.IsCompleted);
            }
            string uuid = mode is "open-br-wrong" or "open-br-crossed-wrong" ? new string('0', 64) : peer.Own.SoftBusUuid;
            byte[] ack = AuthenticatedProxyProtocol.CreateHandshakeAck(Local, received, uuid,
                "org.commshare.fixture", 100, peer.Key, peer.Sequence, 100);
            if (mode == "open-br-refuse")
            {
                Send([.. ack[..DeviceManagerProtocol.HeaderLength], .. SoftBusSessionCipher.Encrypt(
                    peer.Key, peer.Sequence, "{\"ERR_CODE\":23}\0"u8)]);
                return false;
            }
            if (mode.StartsWith("open-br-reset-", StringComparison.Ordinal))
            {
                var fields = new Dictionary<string, object>
                {
                    ["IDENTITY"] = mode == "open-br-reset-other" ? "another open" : received.Identity
                };
                if (mode != "open-br-reset-empty")
                    fields[mode == "open-br-reset-alternate" ? "ERROR_CODE" : "ERR_CODE"] =
                        mode == "open-br-reset-zero" ? 0 : -37;
                if (mode == "open-br-reset-conflict") fields["ERROR_CODE"] = -38;
                var reset = AuthenticatedProxyProtocol.CreateControl(3, Local, received.PeerChannelId, received.Identity,
                    peer.Key, peer.Sequence);
                Send([.. reset[..DeviceManagerProtocol.HeaderLength], .. SoftBusSessionCipher.Encrypt(
                    peer.Key, peer.Sequence, [.. JsonSerializer.SerializeToUtf8Bytes(fields), 0])]);
                return false;
            }
            if (ChangedStation) await Task.Delay(112, token);
            Send(ack);
            if (mode == "open-br-wrong") return false;
            if (mode == "open-br-crossed-wrong")
            {
                earlyLife.Cancel();
                await RejectAsync<OperationCanceledException>(() => early!);
                return false;
            }
            if (early != null) await early;
            if (mode == "open-br-both") Send(ack.ToArray());
            if (mode == "open-br-changed")
            {
                Send(AuthenticatedProxyProtocol.CreateHandshakeAck(Local + 1, received, uuid,
                    "org.commshare.fixture", 100, peer.Key, peer.Sequence, 100));
                return false;
            }
            void Control(byte type) => Send(AuthenticatedProxyProtocol.CreateControl(type, Local,
                received.PeerChannelId, received.Identity, peer.Key, peer.Sequence));
            Control(4);
            var keep = await packets.Reader.ReadAsync(token);
            That(keep.Type == 5 && keep.ReceiverChannelId == Local && keep.SenderChannelId == received.PeerChannelId);
            using var pong = AuthenticatedProxyProtocol.DecryptControl(keep, peer.Key, peer.Sequence);
            That(pong.RootElement.GetProperty("IDENTITY").GetString() == received.Identity);
            if (NoStatus)
            {
                await Task.Delay(ChangedStation ? 719 : 480, token);
                Control(3);
                return mode is not ("open-br-silent" or "open-br-verified-silent");
            }
            byte[] status = new byte[38];
            status[16] = 18;
            status[20] = 2;
            status[22] = 1;
            if (mode == "open-br-status") status[24] = 2;
            foreach (var part in AuthenticatedProxyProtocol.CreateBusinessFrames(Local, received.PeerChannelId,
                received.SessionKey32, 7, 2, status)) Send(part);
            using var assembler = new AuthenticatedProxyProtocol.BusinessAssembler(Local, received.PeerChannelId, received.SessionKey32);
            var confirmation = assembler.Accept(await packets.Reader.ReadAsync(token));
            That(confirmation is { Flags: 1, Sequence: 7 } && confirmation.Payload.SequenceEqual(new byte[] { 0, 0, 0, 7 }));
            if (Closes) Control(3);
            if (mode == "open-br-late-ack") Send(ack.ToArray());
            return mode != "open-br-status";
        }
        finally { CryptographicOperations.ZeroMemory(received.SessionKey32); }
    }
}
