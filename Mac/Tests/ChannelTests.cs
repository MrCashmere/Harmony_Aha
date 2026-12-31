using System.Net.Sockets;
using static GroupTests;
using static TestStation;

internal static class ChannelTests
{
    // A peer may consume the bytes and start its next request before our
    // asynchronous write returns. Sample the state at that exact boundary.
    private sealed class ReplyStream(Func<bool> recorded) : MemoryStream
    {
        internal bool RecordedAtWrite { get; private set; }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var result = base.WriteAsync(buffer, cancellationToken);
            RecordedAtWrite = recorded();
            return result;
        }
    }

    private static ShareException Timeout(params SharingEvent[] changes)
    {
        var progress = new ChannelProgress(new Observer());
        progress.Start();
        foreach (var change in changes)
            progress.Record(change);
        return progress.Timeout();
    }

    private static JsonElement Link(int command = 12, string peer = Peer) =>
        JsonSerializer.SerializeToElement(new { KEY_COMMAND_TYPE = command, KEY_MAC = peer });

    private static async Task WithLink(Action<PhoneCallbacks, OwnedP2pLinkLease, StationLink, TestStation,
        TcpListener, CancellationTokenSource> run)
    {
        var wifi = new TestStation { Now = Active };
        var link = new StationLink(wifi, Active, Sample, false, Local);
        await link.PrepareAsync([], null, new Observer(), default);
        That(link.ControlAddress.Equals(Client) && link.NegotiatedMac == Local && link.Mac != Local);
        using var token = new CancellationTokenSource();
        using var p2p = new P2pAuthenticatedContext(Stream.Null, RandomNumberGenerator.GetBytes(32), 12, P2pAuthRole.Client, 2, Sample.OwnerIp, Peer);
        using var lease = new OwnedP2pLinkLease(p2p, link.NegotiatedMac, link.OwnsControlAddress);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        run(new PhoneCallbacks(), lease, link, wifi, listener, token);
    }

    internal static void Add()
    {
        Case("Group return / only the current station can advertise a connected client", () =>
            WithLink((_, _, link, wifi, _, _) =>
            {
                That(link.Advertisement(false) == new ClientAdvertisement(Active.Mac, true));
                That(link.Advertisement(true) == new ClientAdvertisement(Active.Mac, false));
                That(link.NegotiatedMac == Previous.Mac);
                wifi.Addresses.Clear();
                That(Reject<ShareException>(() => link.Advertisement(false)).Fault == Fault.AddressLost);
                wifi.Addresses.Add(Client);
                wifi.Now = Active with { Mac = Local };
                That(Reject<ShareException>(() => link.Advertisement(true)).Fault == Fault.NetworkChanged);
            }));
        Case("Group return / the phone and its access point cannot be advertised as the client", async () =>
        {
            foreach (string mac in new[] { Base, Peer.ToUpperInvariant() })
            {
                var wifi = new TestStation { Now = Active with { Mac = mac } };
                var link = new StationLink(wifi, wifi.Now, Sample, false, Local);
                await link.PrepareAsync([], null, new Observer(), default);
                That(Reject<ShareException>(() => link.Advertisement(false)).Fault == Fault.WifiIdentity);
            }
        });
        Test("Group return / only this association can supply a second GC address and it cannot change the reservation", () =>
        {
            using var p2p = new P2pAuthenticatedContext(Stream.Null, RandomNumberGenerator.GetBytes(32), 12,
                P2pAuthRole.Client, 2, Sample.OwnerIp, Peer);
            bool owned = true;
            using var lease = new OwnedP2pLinkLease(p2p, Local, () => owned)
            {
                AssociatedClientMac = Active.Mac,
                CheckGroup = (json, mac) => GroupCodec.MatchesGroup(json, Sample, mac, Client) ? Client : null
            };
            byte[]? Invite(string mac, int port)
            {
                var request = OwnerRequest();
                request["KEY_GC_MAC"] = mac;
                request["KEY_GO_PORT"] = port;
                return lease.ConfirmGroup(JsonSerializer.SerializeToElement(request));
            }
            foreach (string mac in new[] { Peer, Base, Previous.Bssid, "02:22:33:44:55:67", "" })
                That(Invite(mac, Sample.AuthPort) == null);
            That(Invite(Active.Mac, Sample.AuthPort + 1) == null && !lease.RemoteUseRetained);
            Parallel.For(0, 16, i =>
            {
                string mac = i % 2 == 0 ? Active.Mac : Local;
                var confirmation = SyntheticPeer.Read(Invite(mac.ToUpperInvariant(), Sample.AuthPort)!);
                That(confirmation.GetProperty("KEY_MAC").ValueEquals(mac));
                That(confirmation.GetProperty("KEY_GC_IP").ValueEquals(Client.ToString()));
            });
            That(lease.RemoteUseRetained);
            That(Invite(Active.Mac, Sample.AuthPort) != null);
            That(Invite(Local, Sample.AuthPort + 1) == null);
            That(SyntheticPeer.Read(lease.Handle(Link())!).GetProperty("KEY_MAC").ValueEquals(Active.Mac));
            lease.Handle(Link(5));
            That(lease.RemoteUseRetained);
            lease.Handle(Link(5));
            That(!lease.RemoteUseRetained);
            That(SyntheticPeer.Read(lease.Handle(Link())!).GetProperty("KEY_MAC").ValueEquals(Local));
            owned = false;
            Reject<InvalidOperationException>(() => Invite(Active.Mac, Sample.AuthPort));
        });
        Case("Group return / unknown owner fields neither grant approval nor announce a changed link", () =>
            WithLink((_, lease, _, _, _, _) =>
            {
                SharingEvent Check(object fields) => lease.CheckOwner(JsonSerializer.SerializeToElement(fields));
                That(Check(new { KEY_RESULT = 7 }) == SharingEvent.OwnerNoAddress);
                That(Check(new { KEY_MAC = "", KEY_GC_IP = "" }) == SharingEvent.OwnerNoAddress);
                That(Check(new { KEY_MAC = "00:00:00:00:00:00", KEY_GC_IP = "0.0.0.0" }) == SharingEvent.OwnerNoAddress);
                That(Check(new { KEY_GC_IP = Sample.OwnerIp.ToString() }) == SharingEvent.OwnerNoAddress);
                That(Check(new { KEY_MAC = Peer }) == SharingEvent.OwnerNoAddress);
                That(Check(new { KEY_MAC = Base }) == SharingEvent.OwnerChanged);
                That(Check(new { KEY_GC_IP = Client.ToString() }) == SharingEvent.OwnerChanged);
                That(Check(new { KEY_MAC = Peer, KEY_GC_IP = Sample.OwnerIp.ToString() }) == SharingEvent.OwnerConfirmed);
                Reject<InvalidDataException>(() => Check(new { KEY_GC_IP = "192.168.049.1" }));
                Reject<InvalidDataException>(() => Check(new { KEY_MAC = 1 }));
                That(!lease.RemoteUseRetained);
            }));
        Test("Group return / late owner information never advances mobile approval or conceals a mismatch", () =>
        {
            var log = new Observer();
            var progress = new ChannelProgress(log);
            progress.Start();
            foreach (var update in new[] { SharingEvent.CheckingOwner, SharingEvent.OwnerNoReply, SharingEvent.EndpointAgreed,
                SharingEvent.OwnerConfirmed, SharingEvent.OwnerNoAddress, SharingEvent.OwnerNoReply })
                progress.Record(update);
            That(log.Events[^1].Channel is { Owner: OwnerCheck.Confirmed, Step: ChannelStep.Connect,
                Signal: ChannelPath.None, InitialAccepted: false });
            progress.Record(SharingEvent.OwnerChanged);
            progress.Record(SharingEvent.OwnerConfirmed);
            That(progress.Timeout() is { Fault: Fault.GroupChanged, Channel.Owner: OwnerCheck.Changed });
        });
        Test("Group return / only the original GO and invitation are eligible on the current link", () =>
        {
            var request = OwnerRequest();
            bool Match(IPAddress? actual = null) => GroupCodec.MatchesGroup(
                JsonSerializer.SerializeToElement(request), Sample, Local, actual ?? Client);
            That(Match());
            That(!Match(Sample.OwnerIp) && !Match(IPAddress.Parse("192.168.48.1")));
            foreach (var item in new Dictionary<string, object>
            {
                ["KEY_COMMAND_TYPE"] = 9, ["KEY_VERSION"] = 3, ["KEY_ROLE"] = 3, ["KEY_EXPECTED_ROLE"] = 3,
                ["KEY_CONTENT_TYPE"] = 3, ["KEY_RESULT"] = -1, ["KEY_BRIDGE_SUPPORTED"] = true,
                ["KEY_GO_IP"] = "192.168.49.19", ["KEY_GC_IP"] = "192.168.49.30",
                ["KEY_IP"] = "192.168.49.30", ["KEY_MAC"] = Base, ["KEY_GO_MAC"] = Base,
                ["KEY_GC_MAC"] = Peer, ["KEY_GO_PORT"] = 12000,
                ["KEY_GROUP_CONFIG"] = "another\n" + Base + "\nsample-only\n5220\n1"
            })
            {
                request = OwnerRequest();
                request[item.Key] = JsonSerializer.SerializeToNode(item.Value);
                That(!Match());
            }
            foreach (var field in new[] { "KEY_GO_PORT", "KEY_GC_MAC", "KEY_VERSION", "KEY_EXPECTED_ROLE", "KEY_GROUP_CONFIG" })
            {
                request = OwnerRequest();
                request.Remove(field);
                That(!Match());
                request[field] = new System.Text.Json.Nodes.JsonArray();
                That(!Match());
            }
            foreach (var changed in new[] { Sample with { Bssid = Local }, Sample with { Password = "other-private" },
                Sample with { Frequency = 5200 }, Sample with { Dhcp = false } })
                That(!GroupCodec.MatchesGroup(JsonSerializer.SerializeToElement(OwnerRequest()), changed, Local, Client));
        });
        Test("Group return / DHCP proposal never replaces the actual address and static leases cannot change", () =>
        {
            var request = OwnerRequest();
            var lease = IPAddress.Parse("192.168.49.7");
            bool Match(Offer group) => GroupCodec.MatchesGroup(JsonSerializer.SerializeToElement(request), group, Local, lease);
            That(Match(Sample));
            request["KEY_GC_IP"] = "";
            That(Match(Sample));
            request["KEY_GC_IP"] = lease.ToString();
            That(Match(Sample));
            request["KEY_GROUP_CONFIG"] = request["KEY_GROUP_CONFIG"]!.ToString()[..^1] + "0";
            That(!Match(Sample with { Dhcp = false }));
            That(Match(Sample with { Dhcp = false, ClientIp = lease }));
        });
        Test("Group return / duplicate invitations share a single use, separate from normal reuse", () =>
        {
            using var p2p = new P2pAuthenticatedContext(Stream.Null, RandomNumberGenerator.GetBytes(32), 12,
                P2pAuthRole.Client, 2, Sample.OwnerIp, Peer);
            int ended = 0;
            bool live = true;
            using var lease = new OwnedP2pLinkLease(p2p, Local, () => live)
            {
                PeerDisconnected = () => ended++,
                CheckGroup = (json, mac) => GroupCodec.MatchesGroup(json, Sample, mac, Client) ? Client : null
            };
            var request = JsonSerializer.SerializeToElement(OwnerRequest());
            using var go = new OwnedP2pLinkLease(p2p, Local, () => true);
            That(go.ConfirmGroup(request) == null);
            That(lease.ConfirmGroup(Link(8, Base)) == null && !lease.RemoteUseRetained);
            Parallel.For(0, 8, _ =>
            {
                byte[] bytes = lease.ConfirmGroup(request)!;
                var result = SyntheticPeer.Read(bytes);
                That(result.GetProperty("KEY_COMMAND_TYPE").GetInt32() == 9 && result.GetProperty("KEY_CONTENT_TYPE").GetInt32() == 3);
                That(result.GetProperty("KEY_RESULT").GetInt32() == 0 && result.GetProperty("KEY_VERSION").GetInt32() == 2);
                That(result.GetProperty("KEY_MAC").ValueEquals(Local) && result.GetProperty("KEY_IP").ValueEquals(Client.ToString()));
                That(!Encoding.UTF8.GetString(bytes).Contains(Sample.Password));
            });
            That(lease.RemoteUseRetained && lease.Handle(Link()) != null);
            lease.Handle(Link(5));
            That(lease.RemoteUseRetained && ended == 0);
            lease.Handle(Link(5));
            That(!lease.RemoteUseRetained && ended == 0);
            live = false;
            Reject<InvalidOperationException>(() => lease.ConfirmGroup(request));
            live = true;
            lease.Handle(Link(5));
            That(ended == 1);
            Reject<ObjectDisposedException>(() => lease.ConfirmGroup(request));
        });
        Case("Channel / EOF on a frame boundary differs from a truncated initial application packet", async () =>
        {
            var key = RandomNumberGenerator.GetBytes(32);
            byte[] packet = TcpDirectDataCodec.Encode(key, 2, 0, new byte[38]);
            using var whole = new MemoryStream(packet);
            That((await TcpDirectDataCodec.ReadAsync(whole, key, default)).Payload.Length == 38);
            await RejectAsync<EndOfStreamException>(() => TcpDirectDataCodec.ReadAsync(whole, key, default));
            for (int n = 1; n < packet.Length; n++)
            {
                using var partial = new MemoryStream(packet, 0, n);
                await RejectAsync<InvalidDataException>(() => TcpDirectDataCodec.ReadAsync(partial, key, default));
            }
        });
        Case("Channel / endpoint request buffered before pump startup is answered and recorded", async () =>
        {
            var key = RandomNumberGenerator.GetBytes(32);
            var request = TcpDirectProtocol.CreateEndpointRequest(Sample.OwnerIp, 57001, Client, 100);
            var frame = TcpDirectProtocol.CreateEndpointTransfer(key, 42, P2pAuthRole.Server, 1, 3, request);
            using var stream = new MemoryStream();
            stream.Write(SoftBusFrames.Encode(frame));
            long boundary = stream.Position;
            stream.Position = 0;
            var seen = new List<SharingEvent>();
            await using var control = new P2pAuthenticatedChannel(stream, key, 42, P2pAuthRole.Client, 2,
                Client, Sample.OwnerIp, 57002, 501, default, progress: seen.Add);
            await RejectAsync<EndOfStreamException>(() => control.Completion);
            That(seen.SequenceEqual(new[] { SharingEvent.WifiEndpoint }));
            stream.Position = boundary;
            var response = await P2pTcpAuthenticationServer.ReadAsync(stream, default);
            var reply = TcpDirectProtocol.DecryptEndpointReply(response, key, 42, P2pAuthRole.Server, 3);
            That(TcpDirectProtocol.ParseEndpointReply(reply, Client).Port == 57002);
        });
        Case("Channel / Wi-Fi reuse and endpoint paths are visible before the peer can react to a reply", async () =>
        {
            foreach (bool reuse in new[] { true, false })
            {
                var key = RandomNumberGenerator.GetBytes(32);
                using var p2p = new P2pAuthenticatedContext(Stream.Null, key, 42, P2pAuthRole.Client, 2, Sample.OwnerIp, Peer);
                using var lease = new OwnedP2pLinkLease(p2p, Local, () => true);
                var changes = new List<SharingEvent>();
                var expected = reuse ? SharingEvent.WifiReuse : SharingEvent.WifiEndpoint;
                using var stream = new ReplyStream(() => changes.Count == 1 && changes[0] == expected);
                var payload = reuse ? JsonSerializer.SerializeToUtf8Bytes(Link()) :
                    TcpDirectProtocol.CreateEndpointRequest(Sample.OwnerIp, 57001, Client, 100);
                var message = new AuthenticationFrame(WifiDirectNegotiation.ConnectionDataType, reuse ? 15 : 16,
                    3, 0, SoftBusSessionCipher.Encrypt(key, 42, payload));
                stream.Write(SoftBusFrames.Encode(new ConnectionFrame(14, 1, 3, SoftBusFrames.EncodeAuthentication(message))));
                stream.Position = 0;
                await using var control = new P2pAuthenticatedChannel(stream, key, 42, P2pAuthRole.Client, 2,
                    Client, Sample.OwnerIp, 57002, 501, default, lease, changes.Add);
                await RejectAsync<EndOfStreamException>(() => control.Completion);
                That(lease.RemoteUseRetained == reuse);
                That(changes.SequenceEqual(new[] { expected }));
                That(stream.RecordedAtWrite);
            }
        });
        Test("Channel / silent close, other application bytes and initial approval are distinct", () =>
        {
            That(Timeout(SharingEvent.InitialVerified, SharingEvent.InitialClosed).Channel is
                { InitialDataReceived: false, InitialAccepted: false, InitialClosed: true, ReusedEndpoint: false });
            That(Timeout(SharingEvent.InitialVerified, SharingEvent.InitialData, SharingEvent.InitialClosed).Channel is
                { InitialDataReceived: true, InitialAccepted: false, InitialClosed: true });
            That(Timeout(SharingEvent.InitialVerified, SharingEvent.InitialAccepted, SharingEvent.EndpointReused).Channel is
                { InitialDataReceived: true, InitialAccepted: true, InitialClosed: false, ReusedEndpoint: true });
        });
        Test("Channel / distinguish endpoint, connection, first reply and no return connection", () =>
        {
            That(Timeout() is { Fault: Fault.ChannelOpenTimeout, Channel.Step: ChannelStep.Endpoint });
            That(Timeout(SharingEvent.EndpointAgreed) is { Fault: Fault.ChannelOpenTimeout, Channel.Step: ChannelStep.Connect });
            That(Timeout(SharingEvent.InitialConnected) is { Fault: Fault.ChannelOpenTimeout, Channel.Step: ChannelStep.InitialReply });
            That(Timeout(SharingEvent.InitialVerified, SharingEvent.InitialAccepted, SharingEvent.InitialClosed)
                is { Fault: Fault.SignalTimeout, Channel: { Step: ChannelStep.Signal, InitialClosed: true, InitialAccepted: true } });
        });
        Test("Channel / distinguish unsupported BR or TCP profiles from a missing callback", () =>
        {
            That(Timeout(SharingEvent.InitialVerified, SharingEvent.IncomingTcp) is
                { Fault: Fault.SignalTimeout, Channel.Incoming: IncomingOpen.Tcp });
            That(Timeout(SharingEvent.InitialVerified, SharingEvent.UnsupportedProxy) is
                { Fault: Fault.SignalProfile, Channel.Incoming: IncomingOpen.UnsupportedBluetooth });
            That(Timeout(SharingEvent.InitialVerified, SharingEvent.IncomingTcp, SharingEvent.UnsupportedDirect) is
                { Fault: Fault.SignalProfile, Channel.Incoming: IncomingOpen.UnsupportedTcp });
            That(Timeout(SharingEvent.InitialVerified, SharingEvent.UnsupportedDirect, SharingEvent.SignalBluetooth) is
                { Fault: Fault.MobileTimeout, Channel.Signal: ChannelPath.Bluetooth });
        });
        Test("Channel / distinguish initialization, availability, activation and data-session timeouts", () =>
        {
            That(Timeout(SharingEvent.SignalTcp) is { Fault: Fault.MobileTimeout, Channel.Step: ChannelStep.Capability });
            That(Timeout(SharingEvent.Capability) is { Fault: Fault.MobileTimeout, Channel.Step: ChannelStep.Modem });
            That(Timeout(SharingEvent.ModemReady, SharingEvent.MobileUnavailable) is
                { Fault: Fault.MobileUnavailable, Channel.MobileReady: false });
            That(Timeout(SharingEvent.MobileUnavailable, SharingEvent.MobileAvailable, SharingEvent.ActivationSent) is
                { Fault: Fault.MobileTimeout, Channel: { MobileReady: true, Step: ChannelStep.Activation } });
            That(Timeout(SharingEvent.ActivationAccepted, SharingEvent.ConfigurationReceived) is
                { Fault: Fault.UserTimeout, Channel: { Step: ChannelStep.User, ConfigurationReceived: true } });
        });
        Test("Channel / delayed control frames cannot regress a live data session or overwrite a final result", () =>
        {
            var log = new Observer();
            var p = new ChannelProgress(log);
            p.Start();
            p.Record(SharingEvent.SignalBluetooth);
            p.Record(SharingEvent.InitialVerified);
            p.Record(SharingEvent.SignalBluetooth);
            That(log.Events.Count == 2 && log.Events[^1].Channel?.Step == ChannelStep.Capability);
            p.Record(SharingEvent.UserBluetooth);
            p.Mobile(Phase.RequestMobile);
            p.Record(SharingEvent.InitialClosed);
            p.Record(SharingEvent.ConfigurationReceived);
            p.Mobile(Phase.AuthorizeRoute);
            var e = p.Timeout();
            p.Record(SharingEvent.InitialAccepted);
            That(e is { Fault: Fault.RouteTimeout, Channel: { User: ChannelPath.Bluetooth, Step: ChannelStep.Route,
                InitialClosed: true, InitialAccepted: false, ConfigurationReceived: true } });
            That(log.Events.Count == 4 && log.Events[^1].Phase == Phase.AuthorizeRoute);
        });
        Test("Channel / combined return paths are deduplicated and diagnostic fields stay bounded", () =>
        {
            var log = new Observer();
            var p = new ChannelProgress(log);
            p.Start();
            p.Record(SharingEvent.CheckingOwner);
            for (int i = 0; i < 128; i++)
            {
                p.Record(SharingEvent.WifiReuse);
                p.Record(SharingEvent.BluetoothReuse);
                p.Record(SharingEvent.BluetoothEndpoint);
                p.Record(SharingEvent.WifiEndpoint);
                p.Record(SharingEvent.GroupMismatch);
                p.Record(SharingEvent.BluetoothGroup);
                p.Record(SharingEvent.WifiGroup);
                p.Record(SharingEvent.OwnerConfirmed);
            }
            That(log.Events.Count == 10);
            var e = p.Failure(Fault.MobileDeclined, 7);
            That(e.PeerCode == 7 && e.Channel is { Endpoint: ChannelPath.Both, Reuse: ChannelPath.Both,
                GroupRequest: ChannelPath.Both, GroupMismatch: true, Owner: OwnerCheck.Confirmed });
            var fields = JsonSerializer.SerializeToElement(e.Channel).EnumerateObject();
            That(fields.Count() == 25 && fields.All(x => x.Value.ValueKind != JsonValueKind.String ||
                x.Name is "Step" or "Reuse" or "Endpoint" or "Incoming" or "Signal" or "User" or "Initial"
                    or "GroupRequest" or "Owner" or "Firewall" or "EarlyCallback"));
            var alternative = new ChannelProgress(log, true);
            alternative.Start();
            alternative.Record(SharingEvent.InitialVerified);
            for (int i = 0; i < 100; i++) alternative.Record(SharingEvent.BluetoothInner);
            That(log.Events.Count == 13);
            That(alternative.Timeout() is { Fault: Fault.SignalTimeout, Channel: { Initial: ChannelPath.Bluetooth,
                BluetoothInner: true, InitialAccepted: false, Signal: ChannelPath.None } });
        });
        Case("Channel / only the first post-handshake close sets the diagnostic lifetime", async () =>
        {
            var log = new Observer();
            var progress = new ChannelProgress(log);
            progress.Start();
            progress.Record(SharingEvent.InitialVerified);
            progress.Record(SharingEvent.InitialClosed);
            var first = log.Events.Last().Channel;
            That(first is { SilentClose: true, InitialLifetimeMs: >= 0 });
            await Task.Delay(15);
            progress.Record(SharingEvent.InitialClosed);
            var final = progress.Timeout();
            That(log.Events.Count == 3 && final.Channel?.InitialLifetimeMs == first?.InitialLifetimeMs);
            That(Timeout(SharingEvent.InitialClosed).Channel?.InitialLifetimeMs == null);
        });
        Case("Channel / initial close does not restart the hard deadline or admit late callbacks", async () =>
        {
            That(ChannelProgress.SignalLimit.TotalSeconds == 30 && ChannelProgress.AfterClose.TotalSeconds == 25);
            var h = new MobileHandshake();
            var pending = h.WaitAsync(default, TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(5));
            h.InitialClosed();
            That(await pending.WaitAsync(TimeSpan.FromSeconds(2)) == "mobile-timeout" && !h.AdmitSignal());
        });
        Case("Channel / user cancellation while waiting after EOF stays cancellation", async () =>
        {
            using var token = new CancellationTokenSource();
            var h = new MobileHandshake();
            h.InitialClosed();
            var pending = h.WaitAsync(token.Token, ChannelProgress.SignalLimit, ChannelProgress.AfterClose);
            token.Cancel();
            await RejectAsync<OperationCanceledException>(() => pending);
        });
        Case("Channel / a valid phone refusal wins over grace and prevents signal admission", async () =>
        {
            var h = new MobileHandshake();
            var pending = h.WaitAsync(default, ChannelProgress.SignalLimit, ChannelProgress.AfterClose);
            var response = new byte[38];
            response[16] = 18;
            response[20] = 2;
            response[24] = 11;
            h.Observe(response.AsSpan(0, 37));
            That(h.Pending);
            h.Observe(response);
            response[24] = 0;
            h.Observe(response);
            That(await pending == "mobile-rejected" && h.Result == 11 && !h.AdmitSignal());
        });
        Case("Channel / interface reply is restricted to the active peer and negotiated interface", () =>
            WithLink((callbacks, lease, link, wifi, _, _) =>
            {
                JsonElement Query(string name = "p2p0", string peer = Peer) =>
                    JsonSerializer.SerializeToElement(new { KEY_COMMAND_TYPE = 30, KEY_INTERFACE_NAME = name, KEY_MAC = peer });
                That(callbacks.InterfaceReply(Query()) == null);
                That(lease.InterfaceReply(Query("en0"), Client) == null);
                That(lease.InterfaceReply(Query(peer: Base), Client) == null);
                That(lease.InterfaceReply(Link(), Client) == null);
                Reject<InvalidDataException>(() => lease.InterfaceReply(Query(), Sample.OwnerIp));
                var fields = SyntheticPeer.Read(lease.InterfaceReply(Query(), link.ControlAddress)!);
                That(fields.EnumerateObject().Count() == 3 && fields.GetProperty("KEY_COMMAND_TYPE").GetInt32() == 31);
                That(fields.GetProperty("KEY_MAC").GetString() == Local && fields.GetProperty("KEY_GC_IP").GetString() == Client.ToString());
                That(!lease.RemoteUseRetained);
                wifi.Now = Other;
                Reject<InvalidOperationException>(() => lease.InterfaceReply(Query(), Client));
            }));
        Case("Channel / reuse retains only the negotiated peer and releases without killing the base link", () =>
            WithLink((callbacks, lease, link, _, listener, token) =>
            {
                That(callbacks.Reuse(Link()) == null && !callbacks.Release(Link(5)));
                using var scope = callbacks.Register(lease, link, listener, 501, new(new Observer()), token.Token);
                Reject<InvalidOperationException>(() => callbacks.Register(lease, link, listener, 501, new(new Observer()), token.Token));
                Reject<InvalidDataException>(() => lease.Handle(Link(peer: Base)));
                That(!lease.RemoteUseRetained);
                var reply = SyntheticPeer.Read(lease.Handle(Link())!);
                That(reply.GetProperty("KEY_MAC").GetString() == Local && lease.RemoteUseRetained);
                Reject<InvalidDataException>(() => callbacks.Release(Link(5, Base)));
                That(callbacks.Release(Link(5)) && !callbacks.Release(Link(5)) && link.OwnsControlAddress());
                scope.Dispose();
                That(callbacks.Reuse(Link()) == null);
            }));
        Case("Channel / an early BR callback waits only during verified listener publication", async () =>
        {
            Task early = Task.CompletedTask;
            await WithLink((callbacks, lease, link, _, listener, token) =>
            {
                var station = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                That(callbacks.AwaitListenerAsync(station.Task, token.Token).IsCompletedSuccessfully);
                callbacks.ExpectListener();
                early = callbacks.AwaitListenerAsync(station.Task, token.Token).AsTask();
                That(!early.IsCompleted);
                var progress = new ChannelProgress(new Observer());
                using var scope = callbacks.Register(lease, link, listener, 501, progress, token.Token);
                That(progress.Timeout().Channel?.EarlyCallback == ListenerWait.Ready);
                scope.Dispose();
                That(callbacks.AwaitListenerAsync(station.Task, token.Token).IsCompletedSuccessfully);
                That(callbacks.Reuse(Link()) == null && !station.Task.IsCompleted);
            });
            await early.WaitAsync(TimeSpan.FromSeconds(1));
        });
        Case("Channel / expired listener wait does not publish or stall later BR requests", async () =>
        {
            var early = new PhoneCallbacks();
            var station = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            early.ExpectListener();
            await early.AwaitListenerAsync(station.Task, default).AsTask().WaitAsync(TimeSpan.FromSeconds(3));
            That(early.AwaitListenerAsync(station.Task, default).IsCompletedSuccessfully && early.Reuse(Link()) == null);
            await WithLink((_, lease, link, _, listener, token) =>
            {
                var progress = new ChannelProgress(new Observer());
                using var scope = early.Register(lease, link, listener, 501, progress, token.Token);
                That(progress.Timeout().Channel?.EarlyCallback == ListenerWait.Expired);
            });
        });
        Test("Channel / simultaneous releases consume only owned uses and close the group exactly once", () =>
        {
            using var p2p = new P2pAuthenticatedContext(Stream.Null, RandomNumberGenerator.GetBytes(32), 12,
                P2pAuthRole.Client, 2, Sample.OwnerIp, Peer);
            int ended = 0;
            using var lease = new OwnedP2pLinkLease(p2p, Local, () => true)
                { PeerDisconnected = () => Interlocked.Increment(ref ended) };
            Parallel.For(0, 8, _ => That(lease.Handle(Link()) != null));
            Reject<InvalidDataException>(() => lease.Handle(Link(32, Base)));
            Parallel.For(0, 7, _ => That(lease.Handle(Link(5)) == null));
            That(lease.RemoteUseRetained && ended == 0);
            lease.Handle(Link(5));
            That(!lease.RemoteUseRetained && ended == 0);
            lease.Handle(Link(5));
            That(ended == 1);
            Reject<ObjectDisposedException>(() => lease.Handle(Link()));
            Reject<ObjectDisposedException>(() => lease.Handle(Link(32)));
            That(ended == 1);
        });
        Test("Channel / the single-transport caller keeps idempotent reuse and its own link lifetime", () =>
        {
            using var p2p = new P2pAuthenticatedContext(Stream.Null, RandomNumberGenerator.GetBytes(32), 12,
                P2pAuthRole.Client, 2, Sample.OwnerIp, Peer);
            using var lease = new OwnedP2pLinkLease(p2p, Local, () => true);
            lease.Handle(Link());
            lease.Handle(Link());
            That(lease.RemoteUseRetained);
            lease.Handle(Link(5));
            That(!lease.RemoteUseRetained);
            lease.Handle(Link(5));
            Reject<NotSupportedException>(() => lease.Handle(Link(32)));
            That(lease.Handle(Link()) != null);
        });
        Case("Channel / failed or cancelled setup never publishes an early BR callback", async () =>
        {
            var callbacks = new PhoneCallbacks();
            var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            callbacks.ExpectListener();
            using var token = new CancellationTokenSource();
            var cancelled = callbacks.AwaitListenerAsync(pending.Task, token.Token).AsTask();
            token.Cancel();
            await RejectAsync<OperationCanceledException>(() => cancelled);
            var closed = callbacks.AwaitListenerAsync(pending.Task, default).AsTask();
            pending.TrySetResult();
            await closed.WaitAsync(TimeSpan.FromSeconds(1));
            That(callbacks.Reuse(Link()) == null);
        });
        Case("Channel / switching AP, losing the address or cancelling prevents a reuse response", () =>
            WithLink((callbacks, lease, link, wifi, listener, token) =>
            {
                using var scope = callbacks.Register(lease, link, listener, 501, new(new Observer()), token.Token);
                wifi.Now = Other;
                That(Reject<ShareException>(() => callbacks.Reuse(Link())).Fault == Fault.NetworkChanged);
                wifi.Now = Active;
                wifi.Addresses.Clear();
                That(Reject<ShareException>(() => callbacks.Reuse(Link())).Fault == Fault.AddressLost);
                wifi.Addresses.Add(Client);
                That(Reject<ShareException>(() => callbacks.Reuse(Link())).Fault == Fault.DataChannel);
                token.Cancel();
                Reject<OperationCanceledException>(() => callbacks.Reuse(Link()));
                That(!lease.RemoteUseRetained);
            }));
        Case("Channel / BR endpoint cannot name a different address or return an unrelated listener", () =>
            WithLink((callbacks, lease, link, _, listener, token) =>
            {
                using var radio = new TestRadio();
                var key = RandomNumberGenerator.GetBytes(32);
                var br = new AuthenticatedSessionContext(radio, Fixture.Identity(), new('B', 64), new('F', 64), new('C', 64), 8, key, [], new(), null);
                ConnectionFrame Request(IPAddress from, IPAddress to, long seq = 7, int flag = 0) => new(14, seq, 3,
                    SoftBusFrames.EncodeAuthentication(new(WifiDirectNegotiation.ConnectionDataType, 16, 30, flag,
                        SoftBusSessionCipher.Encrypt(key, 8, TcpDirectProtocol.CreateEndpointRequest(from, 1234, to, 501)))));
                var request = Request(Sample.OwnerIp, Client);
                That(callbacks.Reply(br, request, 2) == null);
                listener.Start();
                using var scope = callbacks.Register(lease, link, listener, 501, new(new Observer()), token.Token);
                Reject<InvalidDataException>(() => callbacks.Reply(br, Request(Resolver, Client), 2));
                Reject<InvalidDataException>(() => callbacks.Reply(br, Request(Sample.OwnerIp, Resolver), 2));
                Reject<InvalidDataException>(() => callbacks.Reply(br, Request(Sample.OwnerIp, Client, 2), 2));
                Reject<InvalidDataException>(() => callbacks.Reply(br, Request(Sample.OwnerIp, Client, flag: 1), 2));
                That(Reject<ShareException>(() => callbacks.Reply(br, request, 2)).Fault == Fault.DataChannel);
                scope.Dispose();
                That(callbacks.Reply(br, request, 2) == null);
            }));
    }
}
