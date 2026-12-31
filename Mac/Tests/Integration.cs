using System.Buffers.Binary;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading.Channels;
using static GroupTests;
using static TestStation;

internal static class Integration
{
    // Exercise the actual signal actor without any network interface.
    private sealed class InMemorySignal(Channel<byte[]> incoming, Channel<byte[]> outgoing) : IApplicationByteSession
    {
        public string SessionName => SessionProbe.SignalSession;
        public int Mtu => 65535;
        public ApplicationTransport Transport => ApplicationTransport.BrProxy;
        public Task<byte[]> ReceiveAsync(CancellationToken token) => incoming.Reader.ReadAsync(token).AsTask();
        public Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken token) => outgoing.Writer.WriteAsync(data.ToArray(), token).AsTask();
    }

    internal static void AddSignalGate()
    {
        foreach (bool refuse in new[] { false, true })
            Case("Invitation / " + (refuse ? "refusal" : "cancellation") + " before Wi-Fi blocks data and releases activation", async () =>
            {
                using var peer = new SyntheticPeer();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                var token = timeout.Token;
                var outgoing = Channel.CreateBounded<byte[]>(8);
                var incoming = Channel.CreateBounded<byte[]>(8);
                var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                await using var runtime = new SharedModemRuntime(peer.Client.Identity.DeviceId, peer.Own.DeviceId, true,
                    (_, _, _) => throw new Exception("Unexpected user session"))
                {
                    UserLinkReady = gate.Task, StopOnMobileFailure = true,
                    Trace = (k, _) => { if (k == LinkEvent.DataWaitingForLink) waiting.TrySetResult(); }
                };
                Task reader = runtime.HandleSessionAsync(new InMemorySignal(incoming, outgoing), token);
                await InitializeSignal(new InMemorySignal(outgoing, incoming), peer, null, null, token);
                That((await outgoing.Reader.ReadAsync(token)).SequenceEqual(NetworkActivation.CreateRequest(true)));
                That(!reader.IsCompleted && !runtime.CanAdmit(SessionProbe.UserSession));
                var response = Message(14026, 300);
                Write(response, 288, 12);
                Write(response, 292, 1);
                if (refuse) Write(response, 296, 5);
                await incoming.Writer.WriteAsync(response, token);
                if (refuse)
                {
                    await runtime.Completion.WaitAsync(token);
                    gate.TrySetResult();
                    That(runtime.ActivationRefusal == 5);
                    await runtime.DisposeAsync();
                }
                else
                {
                    That((await outgoing.Reader.ReadAsync(token)).Length == 296);
                    var admission = runtime.WaitForActivationAsync(token);
                    await waiting.Task.WaitAsync(token);
                    That(!admission.IsCompleted && !runtime.CanAdmit(SessionProbe.UserSession));
                    await runtime.DisposeAsync();
                    await admission.WaitAsync(token);
                    gate.TrySetResult();
                }
                await reader;
                That((await outgoing.Reader.ReadAsync(token)).SequenceEqual(NetworkActivation.CreateRequest(false)));
                That(!outgoing.Reader.TryRead(out _) && !runtime.CanAdmit(SessionProbe.UserSession));
            });
    }
    // The TCP-direct codec requires two distinct real non-loopback addresses.
    // Use only addresses owned by this host. No traffic goes to an external peer.
    internal static void Add()
    {
        Case("Integration / paired BR, P2P, TCP Direct, RIL, phone route, Internet status and deactivation", () => Run(false));
        Case("Integration / data-call completion cannot overtake the control notification", () => Run(true));
    }
    internal static void AddIsolated()
    {
        Case("Isolated / BR signal and approval before phone negotiates Wi-Fi, user on TCP", () => RunIsolated("open-br-signal-first"));
        Case("Isolated / BR signal and approval before phone negotiates Wi-Fi, user on BR", () => RunIsolated("open-br-signal-first-both"));
        Case("Isolated / phone-initiated role exchange before Wi-Fi, endpoint via Bluetooth", () => RunIsolated("open-br-invite-br"));
        Case("Isolated / phone-initiated role exchange before Wi-Fi, endpoint via Wi-Fi", () => RunIsolated("open-br-invite-wifi"));
        Case("Isolated / phone-initiated group with signal and data on Bluetooth", () => RunIsolated("open-br-invite-both"));
        Case("Isolated / UDP DNS transaction, echoed name, source and OS resolution", IsolatedInternet.Dns);
        Case("Isolated / TLS identity and HTTPS status over actual TCP sockets", IsolatedInternet.Https);
        Case("Isolated / MobileClient through negotiated addresses and ports to modem shutdown", () => RunIsolated("proposed"));
        Case("Isolated / MobileClient binds the actual lease when the DHCP proposal differs", () => RunIsolated("dynamic"));
        Case("Isolated / MobileClient static invitation, zero-exit no-route replies, alias, gateway and DNS", () => RunIsolated("darwin"));
        Case("Isolated / MobileClient preauthorized static address with no initial phone or default route", () => RunIsolated("darwin-early"));
        Case("Isolated / BR ledger selects direct callback after silent EOF on a static invitation", () => RunIsolated("ledger"));
        Case("Isolated / BR ledger reuses the first endpoint with BR authentication for signal and data", () => RunIsolated("ledger-reuse"));
        Case("Isolated / a redacted Bluetooth address still permits direct callback without inventing a BR lane", () => RunIsolated("ledger-no-bt-address"));
        Case("Isolated / Bluetooth start, phone acknowledges and closes before Wi-Fi callbacks", () => RunIsolated("open-br-wifi"));
        Case("Isolated / an obsolete Bluetooth acknowledgement after a reset cannot stop a new callback", () => RunIsolated("open-br-late-ack"));
        Case("Isolated / Bluetooth start, duplicate ACK, keepalive and Bluetooth signal and data", () => RunIsolated("open-br-both"));
        Case("Isolated / Bluetooth start uses the authenticated stream without advertising a redacted address", () => RunIsolated("open-br-redacted"));
        Case("Isolated / Bluetooth system messages are distinguished from app approvals and never answered", () => RunIsolated("open-br-inner"));
        Case("Isolated / Bluetooth signal arriving before its initial reply waits for verification", () => RunIsolated("open-br-early"));
        Case("Isolated / a silent Bluetooth close still permits a verified callback", () => RunIsolated("open-br-no-status"));
        Case("Isolated / BR opens once and the owner addresses the live station over BR", () => RunIsolated("open-br-live-br"));
        Case("Isolated / BR opens once and the owner addresses the live station over Wi-Fi", () => RunIsolated("open-br-live-wifi"));
        Case("Isolated / BR opens without a direct cache entry and the phone requests an endpoint over BR", () => RunIsolated("open-br-fresh-br"));
        Case("Isolated / BR opens without a direct cache entry and the phone requests an endpoint over Wi-Fi", () => RunIsolated("open-br-fresh-wifi"));
        Case("Isolated / Wi-Fi starts, owner uses the live client address in a BR invitation", () => RunIsolated("live-br"));
        Case("Isolated / Wi-Fi starts, owner uses the live client address in a Wi-Fi invitation", () => RunIsolated("live-wifi"));
        Case("Isolated / owner queries and reuses the confirmed station over BR", () => RunIsolated("live-reuse-br"));
        Case("Isolated / owner queries and reuses the confirmed station over Wi-Fi", () => RunIsolated("open-br-live-reuse-wifi"));
        Case("Isolated / Wi-Fi signal survives a subsequent silent initial EOF", () => RunIsolated("signal-close"));
        Case("Isolated / BR signal survives a subsequent silent initial EOF", () => RunIsolated("br-signal-close"));
        Case("Isolated / the adapter address remains unchanged across association", () => RunIsolated("same-address"));
        Case("Isolated / phone asks for the listener before the final Wi-Fi authentication ACK", () => RunIsolated("before-port"));
        Case("Isolated / phone requests BR reuse before the final Wi-Fi authentication ACK", () => RunIsolated("before-reuse"));
        Case("Isolated / early reuse followed by one Bluetooth initial open", () => RunIsolated("open-br-before-reuse"));
        Case("Isolated / an early signal receives no reply after the wrong initial identity", () => RunIsolated("open-br-crossed-wrong"));
        Case("Isolated / a changed acknowledgement on an active Bluetooth session stops admission", () => RunIsolated("open-br-changed"));
        Case("Isolated / Bluetooth start does not retry a peer refusal on TCP", () => RunIsolated("open-br-refuse"));
        foreach (string reason in new[] { "code", "alternate", "other", "empty", "conflict", "zero" })
            Case("Isolated / Bluetooth reset before initial ACK, " + reason, () => RunIsolated("open-br-reset-" + reason));
        Case("Isolated / Bluetooth start rejects the wrong phone on a matching channel number", () => RunIsolated("open-br-wrong"));
        Case("Isolated / Bluetooth start honors a negative initial status and cleans up", () => RunIsolated("open-br-status"));
        Case("Isolated / Bluetooth start stops on mobile activation refusal", () => RunIsolated("open-br-decline"));
        Case("Isolated / Bluetooth start cancellation while waiting for ACK restores the original network", () => RunIsolated("open-br-cancel"));
        Case("Isolated / truncated initial data stops promptly and restores without a false clean close", () => RunIsolated("partial-initial"));
        Case("Isolated / BR query returns the negotiated interface before phone reuse", () => RunIsolated("query-br"));
        Case("Isolated / Wi-Fi query returns the negotiated interface before phone reuse", () => RunIsolated("query-wifi"));
        Case("Isolated / silent Bluetooth reset then the group owner confirms over BR on demand", () => RunIsolated("open-br-owner-br"));
        Case("Isolated / silent Bluetooth reset then the group owner confirms over Wi-Fi", () => RunIsolated("open-br-owner-wifi"));
        Case("Isolated / silent TCP close then the group owner confirms over BR", () => RunIsolated("owner-br"));
        Case("Isolated / silent TCP close then the group owner confirms over Wi-Fi", () => RunIsolated("owner-wifi"));
        Case("Isolated / group owner missing its optional interface response still needs the authenticated endpoint", () => RunIsolated("owner-silent"));
        Case("Isolated / late group owner response cannot stand in for a listener response", () => RunIsolated("owner-late"));
        Case("Isolated / a config notification and missing group IP cannot replace the authenticated address", () => RunIsolated("owner-no-address"));
        Case("Isolated / changed group owner IP stops before advertising the callback port", () => RunIsolated("owner-other-address"));
        Case("Isolated / changed group owner MAC stops before advertising the callback port", () => RunIsolated("owner-other-mac"));
        Case("Isolated / late owner mismatch interrupts the initial TCP read", () => RunIsolated("owner-late-wrong"));
        Case("Isolated / late owner mismatch interrupts the initial Bluetooth read", () => RunIsolated("open-br-owner-late-wrong"));
        Case("Isolated / cancellation during the group owner check does not open a session", () => RunIsolated("owner-cancel"));
        Case("Isolated / MobileClient early approval before BR, static alias and teardown", () => RunIsolated("early"));
        Case("Isolated / MobileClient password prompt completes after DHCP, without an alias", () => RunIsolated("late"));
        Case("Isolated / BR retains the authenticated group and obtains its listener despite MAC rotation", () => RunIsolated("darwin-br"));
        Case("Isolated / Wi-Fi reuse and callback endpoint survive EOF on the initial stream", () => RunIsolated("reuse-wifi"));
        Case("Isolated / phone requests BR reuse immediately after the authenticated group handshake", () => RunIsolated("immediate"));
        Case("Isolated / force disconnect during retained BR reuse closes the entire association", () => RunIsolated("force"));
        Case("Isolated / force disconnect over authenticated Wi-Fi also ends the group", () => RunIsolated("force-wifi"));
        Case("Isolated / two applications can retain then release the group across BR and Wi-Fi", () => RunIsolated("two-uses"));
        Case("Isolated / BR signal with a TCP data channel completes activation and shutdown", () => RunIsolated("br-signal"));
        Case("Isolated / a user callback before configuration waits without starting a route", () => RunIsolated("user-first"));
        Case("Isolated / unusable data-call configuration stops before any user callback or routing", () => RunIsolated("bad-config"));
        Case("Isolated / hotspot refusal on initial stream preserves the phone code and pairing", () => RunIsolated("hotspot"));
        Case("Isolated / explicit cancellation during signal wait releases both transports", () => RunIsolated("cancel-callback"));
        Case("Isolated / activation refusal reports the peer code, deactivates and restores the network", () => RunIsolated("decline"));
        Case("Isolated / initial refusal after TCP signal admission stops a pending activation", () => RunIsolated("late-refusal"));
        Case("Isolated / initial refusal after BR signal admission stops a pending activation", () => RunIsolated("late-br-refusal"));
        Case("Isolated / queued signal waits for validation of the first open reply", () => RunIsolated("crossed-initial"));
        Case("Isolated / data open overtaking TCP activation waits for explicit approval", () => RunIsolated("crossed-user"));
        Case("Isolated / data open overtaking BR activation waits for explicit approval", () => RunIsolated("crossed-br"));
        Case("Isolated / pending data open is never accepted if activation is refused", () => RunIsolated("crossed-decline"));
        Case("Isolated / both BR applications can activate and release without a second physical reader", () => RunIsolated("br-both"));
        Case("Isolated / a repeated BR handshake keeps the same app channel and handler", () => RunIsolated("br-retry"));
        Case("Isolated / BR data arriving before TCP approval is retained and opened exactly once", () => RunIsolated("br-early-data"));
        Case("Isolated / early BR data never blocks the BR signal carrying approval", () => RunIsolated("br-both-early"));
        Case("Isolated / early BR data is not acknowledged when the BR signal refuses activation", () => RunIsolated("br-both-decline"));
        Case("Isolated / expired data open is closed and a new approved callback can connect", () => RunIsolated("expire-user"));
    }
    internal static void AddSlowApproval() =>
        Case("SlowApproval / a twelve-second admin decision precedes any phone timer", () => RunIsolated("early", 12000));
    internal static void AddSlowSignal()
    {
        Case("SlowSignal / callback 6.5 seconds after EOF completes activation and shutdown", () => RunIsolated("slow-close"));
        Case("SlowSignal / callback after 13 seconds with the initial session still open completes activation", () => RunIsolated("slow-open"));
    }

    internal static void AddSlowChannel()
    {
        Case("SlowChannel / Bluetooth start reply expiry restores without a second request", () => RunIsolated("open-br-no-reply"));
        Case("SlowChannel / silent Bluetooth close waits for an independent callback then restores", () => RunIsolated("open-br-silent"));
        Case("SlowChannel / changed station, confirmed owner and silent BR close never count as approval", () => RunIsolated("open-br-verified-silent"));
        // Use real production timers, so an early EOF or cancellation race
        // cannot pass just because a unit-test clock skipped ahead.
        foreach (string mode in new[] { "no-endpoint", "no-initial", "no-return-close", "no-return",
            "silent-close", "other-close", "no-modem", "no-service", "no-user", "no-config", "no-route" })
            Case("SlowChannel / restore on " + mode, () => RunIsolated(mode));
    }

    private sealed class LocalRadio(TestRadio radio) : IRadio
    {
        internal int Opens;
        public Task<IReadOnlyList<Phone>> DiscoverAsync(DiscoveryMode mode, Action<Phone> found, CancellationToken token)
            => throw new InvalidOperationException("An existing pairing should not require discovery.");
        public Task<IRfcommTransport> ConnectAsync(Phone phone, CancellationToken token, IFeedback? feedback = null)
        {
            That(phone == Fixture.Phone && ++Opens == 1);
            return Task.FromResult<IRfcommTransport>(radio);
        }
    }
    private static async Task RunIsolated(string mode, int approvalDelayMs = 0)
    {
        // This case must not bind its test listeners to an external adapter.
        IsolatedInternet.RequireLocalOnly();
        using var paired = new SyntheticPeer().Modern();
        using var p2p = new SyntheticPeer(paired).Modern();
        bool bluetoothStart = mode.StartsWith("open-br-", StringComparison.Ordinal);
        if (bluetoothStart || mode is "ledger" or "ledger-reuse" or "ledger-no-bt-address" or "silent-close")
            p2p.RequestCertificate = false;
        using var radio = mode is "ledger-no-bt-address" or "open-br-redacted" ?
            new TestRadio { LocalBluetoothAddress = null } : new TestRadio();
        using var proxy = mode is "open-br-signal-first" or "open-br-signal-first-both" or "open-br-invite-both" or "open-br-early" or "open-br-both" or "open-br-late-ack" or "open-br-inner" or "open-br-redacted" or "open-br-crossed-wrong"
            or "br-signal" or "br-signal-close" or "crossed-br" or "late-br-refusal" or "br-both" or "br-both-early" or "br-retry" or "br-both-decline"
            ? new BluetoothSignal(paired, radio) : null;
        using var data = mode is "open-br-signal-first-both" or "open-br-invite-both" or "open-br-both" or "br-both" or "br-retry" or "br-early-data" or "br-both-early" or "br-both-decline" ? new BluetoothSignal(paired, radio, true) : null;
        var callback = new CallbackPhone(paired, radio, mode, proxy, data);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(
            10000 + approvalDelayMs + callback.DelayMs + 1000 * (callback.Silence?.Seconds ?? 0)));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var adapter = new LocalRadio(radio);
        bool early = bluetoothStart && mode != "open-br-owner-br" || mode is "early" or "darwin-early" or "ledger-reuse" or "silent-close", late = mode == "late";
        bool darwin = bluetoothStart || mode is "darwin" or "darwin-early" or "darwin-br" or "silent-close" || callback.SelectFromLedger || callback.Query || callback.OwnerReturn;
        var wifi = darwin ? RouteTests.StaticPhone() : new TestStation { Addresses = early || late ? [] : [Client] };
        if (mode == "same-address")
            wifi.Joined = Active with { Mac = Previous.Mac };
        var permission = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prompt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        wifi.OnAuthorize = async token =>
        {
            if (darwin && !early)
                return;
            prompt.TrySetResult();
            await permission.Task.WaitAsync(token);
        };
        var vault = new MemoryVault();
        var registry = new Registry(vault);
        registry.SaveProfile(paired.Client);
        byte[] original = vault.Data[Slot.Profile].ToArray();
        var traces = new System.Collections.Concurrent.ConcurrentQueue<LinkEvent>();
        var log = new Observer { Trace = (kind, _) => traces.Enqueue(kind) };
        var net = new SyntheticInternet();
        using var listener = new TcpListener(Sample.OwnerIp, 0);
        listener.Start(1);
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        callback.AuthPort = port;
        List<int> controls = [];
        void PhoneControl(object body)
        {
            That(radio.Incoming.Writer.TryWrite(paired.ServerFrame(WifiDirectNegotiation.ConnectionDataType, 15,
                SoftBusSessionCipher.Encrypt(paired.Key, paired.Sequence, JsonSerializer.SerializeToUtf8Bytes(body)), 71)));
        }
        radio.Sent = frame =>
        {
            if (!paired.Confirmed)
            {
                foreach (var reply in paired.Reply(frame))
                    That(radio.Incoming.Writer.TryWrite(reply));
                return;
            }
            if (frame.Module == 13 && callback.Initial?.Post(frame) == true)
                return;
            if (frame.Module == 13 && data?.Accepts(frame) == true)
            {
                data.Post(frame);
                return;
            }
            if (frame.Module == 13 && proxy != null)
            {
                proxy.Post(frame);
                return;
            }
            var auth = SoftBusFrames.DecodeAuthentication(frame.Payload);
            var request = SyntheticPeer.Read(SoftBusSessionCipher.Decrypt(paired.Key, paired.Sequence, auth.Payload));
            if (callback.BeforeGroup && auth.Module == 15 && request.GetProperty("KEY_COMMAND_TYPE").GetInt32() == 9)
            {
                int kind = request.GetProperty("KEY_CONTENT_TYPE").GetInt32();
                controls.Add(90 + kind);
                if (kind == 2)
                {
                    That(wifi.Now == Previous && request.GetProperty("KEY_GC_MAC").ValueEquals(Local));
                    var invitation = OwnerRequest();
                    invitation["KEY_GO_PORT"] = port;
                    invitation["KEY_GROUP_CONFIG"] = invitation["KEY_GROUP_CONFIG"]!.ToString()[..^1] + "0";
                    PhoneControl(invitation);
                }
                else
                {
                    That(kind == 3 && wifi.Now == Active && p2p.Confirmed);
                    That(request.GetProperty("KEY_MAC").ValueEquals(Local) && request.GetProperty("KEY_IP").ValueEquals(Client.ToString()));
                }
                return;
            }
            if (callback.Accept(auth, request))
                return;
            int command = request.GetProperty("KEY_COMMAND_TYPE").GetInt32();
            controls.Add(command);
            if (command == 5)
                return;
            That(command is 30 or 8);
            var offer = Make();
            offer["KEY_GO_PORT"] = port;
            if (mode == "dynamic")
                offer["KEY_GC_IP"] = "192.168.49.3"; // not assigned in this namespace
            if (early || darwin)
                offer["KEY_GROUP_CONFIG"] = offer["KEY_GROUP_CONFIG"]!.ToString()[..^1] + "0";
            byte[] json = command == 30
                ? JsonSerializer.SerializeToUtf8Bytes(new
                {
                    KEY_COMMAND_TYPE = 31,
                    KEY_MAC = Peer,
                    KEY_GC_IP = ""
                })
                : JsonSerializer.SerializeToUtf8Bytes(offer);
            That(radio.Incoming.Writer.TryWrite(paired.ServerFrame(WifiDirectNegotiation.ConnectionDataType, 15,
                SoftBusSessionCipher.Encrypt(paired.Key, paired.Sequence, json), controls.Count * 2 + 1)));
        };
        async Task RunPhone()
        {
            if (callback.BeforeGroup)
            {
                That(await callback.Initial!.OpenAsync(null, stop, timeout.Token));
                That(wifi.Now == Previous && controls.SequenceEqual(new[] { 30 }));
                if (callback.SignalFirst)
                {
                    await proxy!.OpenAsync(timeout.Token);
                    await InitializeSignal(proxy, p2p, callback, null, timeout.Token);
                    // A pre-created group conflicts with the phone's data lane.
                    // Require one activation and its explicit approval on BR
                    // while the Mac is still on its original network.
                    var activate = await proxy.ReceiveAsync(timeout.Token).WaitAsync(TimeSpan.FromSeconds(2));
                    That(activate.SequenceEqual(NetworkActivation.CreateRequest(true)));
                    That(wifi.Now == Previous && controls.SequenceEqual(new[] { 30 }) && !p2p.Confirmed);
                    byte[] yes = Message(14026, 300);
                    Write(yes, 288, 12);
                    Write(yes, 292, 1);
                    await proxy.SendAsync(yes, timeout.Token);
                    var request = await proxy.ReceiveAsync(timeout.Token);
                    That(BinaryPrimitives.ReadUInt16LittleEndian(request.AsSpan(22)) == 5501);
                    callback.EarlySetup = request;
                    That(wifi.Now == Previous && !traces.Contains(LinkEvent.RouteApproved));
                }
                PhoneControl(PhoneInvitationTests.Roles());
            }
            await PhoneAsync(p2p, listener, Client, Sample.OwnerIp, log, stop, timeout.Token, callback);
        }
        var phone = RunPhone();
        int lookups = 0;
        var client = new MobileClient(registry, adapter, new PairedProtocol(), wifi, new(net), 501, readInboundPolicy: ct =>
        {
            ct.ThrowIfCancellationRequested();
            That(++lookups == 1 && radio.Disposed && wifi.Now == Previous && wifi.Disposals == wifi.ApplyCount);
            return Task.FromResult(mode == "open-br-verified-silent" ? InboundPolicy.Off : InboundPolicy.Unknown);
        }, phoneNegotiates: callback.BeforeGroup);
        var app = client.ConnectAsync(false, log, stop.Token, authorizeAhead: early, bluetoothStart: bluetoothStart);
        try
        {
            if (early || late)
            {
                await prompt.Task.WaitAsync(timeout.Token);
                That(wifi.Activations == 0 && !app.IsCompleted);
                if (early)
                {
                    if (approvalDelayMs > 0)
                    {
                        long start = Environment.TickCount64;
                        await Task.Delay(approvalDelayMs, timeout.Token);
                        That(Environment.TickCount64 - start > 10000 && !app.IsCompleted && wifi.Activations == 0);
                    }
                    That(wifi.Now == Previous && controls.Count == 0 && adapter.Opens == 0);
                    That(log.Events[^1].Phase == Phase.AuthorizeAhead && !paired.Confirmed);
                }
                else
                {
                    That(wifi.Now == Active && controls.SequenceEqual(new[] { 30, 8 }) && adapter.Opens == 1);
                    That(log.Events[^1].Phase == Phase.AuthorizeAddress);
                    wifi.Addresses.Add(Client);
                }
                permission.TrySetResult();
            }
            var first = await Task.WhenAny(phone, app);
            if (first == app && !stop.IsCancellationRequested && !callback.Rejected)
                await app;
            await phone;
            if (callback.Rejected)
            {
                var error = await RejectAsync<ShareException>(() => app);
                if (callback.Silence is { } expiry)
                {
                    That(error.Fault == expiry.Fault && error.Channel?.Step == expiry.Step);
                    var detailsAtEnd = error.Channel!.Value;
                    That(detailsAtEnd.ElapsedMs >= expiry.Seconds * 1000 - 100 && detailsAtEnd.ElapsedMs < expiry.Seconds * 1000 + 9000);
                    if (expiry.Step == ChannelStep.Signal)
                    {
                        That(detailsAtEnd.Firewall == (mode == "open-br-verified-silent" ? InboundPolicy.Off : InboundPolicy.Unknown));
                        That(detailsAtEnd.InitialClosed == (callback.Close || callback.Initial?.Closes == true) &&
                            detailsAtEnd.Signal == ChannelPath.None);
                        That(detailsAtEnd.InitialAccepted == (mode == "no-return-close"));
                        That(detailsAtEnd.InitialDataReceived == (mode is "no-return-close" or "other-close"));
                        That(detailsAtEnd.Incoming == IncomingOpen.None && !detailsAtEnd.ReusedEndpoint);
                        if (mode is "silent-close" or "open-br-silent" or "open-br-verified-silent")
                        {
                            var start = log.Events.First(x => x.Channel?.Step == ChannelStep.Signal).Channel!.Value;
                            var close = log.Events.First(x => x.Channel?.InitialClosed == true).Channel!.Value;
                            That(close.ElapsedMs - start.ElapsedMs >= (bluetoothStart ? 450 : 600) &&
                                close.ElapsedMs - start.ElapsedMs < 2200);
                            That(detailsAtEnd.Initial == (bluetoothStart ? ChannelPath.Bluetooth : ChannelPath.Wifi));
                            That(detailsAtEnd is { Reuse: ChannelPath.None, Endpoint: ChannelPath.None,
                                User: ChannelPath.None, BluetoothInner: false, Refusal: null });
                            That(detailsAtEnd is { SilentClose: true, InitialLifetimeMs: >= 450 and < 2200 });
                            if (mode == "open-br-verified-silent")
                            {
                                That(detailsAtEnd is { InitialLifetimeMs: >= 690, WifiMacChanged: true, Owner: OwnerCheck.Confirmed,
                                    Initial: ChannelPath.Bluetooth, EndpointReuseAdvertised: false, GroupRequest: ChannelPath.None,
                                    EarlyCallback: ListenerWait.None, ConfigurationReceived: false, AssociatedClientSelected: false });
                                That(detailsAtEnd.ElapsedMs - close.ElapsedMs >= 24900);
                            }
                            That(wifi.Addresses.Count == 0 && wifi.Disposals == wifi.ApplyCount);
                            Console.WriteLine($"Silent {detailsAtEnd.Initial} initial closed {close.ElapsedMs - start.ElapsedMs} ms after open");
                        }
                    }
                    if (expiry.Step == ChannelStep.Availability)
                        That(detailsAtEnd.MobileReady == false);
                    if (expiry.Step == ChannelStep.User)
                        That(detailsAtEnd.ConfigurationReceived && detailsAtEnd.User == ChannelPath.None);
                    if (expiry.Step == ChannelStep.Configuration)
                        That(!detailsAtEnd.ConfigurationReceived && detailsAtEnd.User == ChannelPath.Wifi);
                    Console.WriteLine($"Observed {error.Fault} at {detailsAtEnd.Step} after {detailsAtEnd.ElapsedMs} ms");
                }
                else if (callback.LateMismatch)
                    That(error is { Fault: Fault.GroupChanged, Channel: { Step: ChannelStep.InitialReply, Owner: OwnerCheck.Changed } });
                else if (callback.OwnerChanged)
                    That(error is { Fault: Fault.GroupChanged, Channel: { Step: ChannelStep.Endpoint, Owner: OwnerCheck.Changed } });
                else if (mode == "open-br-refuse")
                    That(error is { Fault: Fault.MobileDeclined, PeerCode: 23, Channel: { Step: ChannelStep.InitialReply,
                        Initial: ChannelPath.Bluetooth, Refusal: RefusalSource.BluetoothOpen } });
                else if (mode is "open-br-reset-code" or "open-br-reset-alternate")
                    That(error is { Fault: Fault.MobileDeclined, PeerCode: -37, Channel: { Step: ChannelStep.InitialReply,
                        Initial: ChannelPath.Bluetooth, Refusal: RefusalSource.BluetoothOpen, InitialClosed: false } });
                else if (callback.ResetBeforeReply || mode is "open-br-wrong" or "open-br-crossed-wrong")
                {
                    That(error is { Fault: Fault.DataChannel, Channel: { Step: ChannelStep.InitialReply, Signal: ChannelPath.None } });
                    That(proxy?.HasReply != true);
                }
                else if (mode == "open-br-changed")
                    That(error is { Fault: Fault.DataChannel, Channel: { Step: ChannelStep.Signal, Signal: ChannelPath.None } });
                else if (callback.Force)
                    That(error.Fault == Fault.GroupClosed);
                else if (callback.PartialInitial)
                    That(error is { Fault: Fault.DataChannel, Channel: { Step: ChannelStep.Signal, InitialClosed: false,
                        InitialDataReceived: false, InitialAccepted: false, Signal: ChannelPath.None, ElapsedMs: < 8000 } });
                else if (callback.Hotspot)
                    That(error is { Fault: Fault.MobileDeclined, PeerCode: 2, Channel: { Step: ChannelStep.Signal, Refusal: RefusalSource.Initial } });
                else if (callback.LateRefusal)
                {
                    That(error is { Fault: Fault.MobileDeclined, PeerCode: 2, Channel: { Step: ChannelStep.Activation, Refusal: RefusalSource.Initial } });
                    That(error.Channel?.Signal == (proxy == null ? ChannelPath.Wifi : ChannelPath.Bluetooth));
                }
                else if (callback.Decline)
                    That(error is { Fault: Fault.MobileDeclined, PeerCode: 9, Channel: { Step: ChannelStep.Activation, Refusal: RefusalSource.Activation } });
                else
                    That(error.Fault == Fault.MobileConfiguration && error.Channel is
                        { Step: ChannelStep.Configuration, User: ChannelPath.None, ConfigurationReceived: true });
                That(net.Sites.Count == 0 && !log.Events.Any(e => e.Phase == Phase.ConfigureRoute));
                if (callback.Decline || callback.LateRefusal)
                {
                    That(!log.Events.Any(e => e.Phase == Phase.RequestMobile));
                    That(data?.HasReply != true);
                }
            }
            else
                await RejectAsync<OperationCanceledException>(() => app);
            That(lookups == (callback.Silence?.Fault == Fault.SignalTimeout ? 1 : 0));
            int[] expectedControls = callback.BeforeGroup ? [30, 92, 93, 5] : [30, 8, 5];
            That(controls.SequenceEqual(expectedControls) && radio.Disposed && radio.Pending == 0 && adapter.Opens == 1);
            That(wifi.Now == Previous && vault.Data.Count == 1 && vault.Data[Slot.Profile].SequenceEqual(original));
            That(p2p.LinkHandshake.GetProperty("KEY_IP").GetString() == Client.ToString());
            That(p2p.LinkHandshake.GetProperty("KEY_GC_IP").GetString() == Client.ToString());
            That(p2p.LinkHandshake.GetProperty("KEY_MAC").GetString() == wifi.Joined.Mac);
            That(paired.ClientNode.GetProperty("P2P_MAC_ADDR").GetString() == Previous.Mac);
            That(p2p.ClientNode.GetProperty("P2P_MAC_ADDR").GetString() == wifi.Joined.Mac);
            foreach (var node in new[] { paired.ClientNode, p2p.ClientNode })
            {
                That(((node.GetProperty("FEATURE").GetInt32() & (1 << 1)) != 0) == !bluetoothStart);
                That((node.GetProperty("NEW_CONN_CAP").GetInt32() & (1 << 3)) != 0);
            }
            if (callback.OwnerChanged || callback.OwnerCancelled)
            {
                var finalStep = callback.LateMismatch ? ChannelStep.InitialReply : ChannelStep.Endpoint;
                That(!log.Events.Any(e => e.Channel?.Step > finalStep ||
                    e.Phase is Phase.RequestMobile or Phase.ConfigureRoute or Phase.Online));
                That(net.Sites.Count == 0 && wifi.Disposals == wifi.ApplyCount);
                return;
            }
            if (callback.Initial is { } initial)
            {
                That(initial.Opens == 1);
                That(initial.Resets == (mode is "open-br-both" or "open-br-decline" or "open-br-status"
                    or "open-br-redacted" or "open-br-inner" or "open-br-changed" or "open-br-before-reuse" ? 1 : 0));
                That(log.Events.Where(x => x.Channel.HasValue).All(x => x.Channel!.Value.Initial == ChannelPath.Bluetooth));
                if (callback.Rejected || callback.CancelCallback)
                {
                    That(!log.Events.Any(e => e.Phase is Phase.RequestMobile or Phase.AuthorizeRoute or Phase.Online));
                    That(wifi.Addresses.Count == 0 && wifi.Disposals == wifi.ApplyCount);
                }
            }
            if (callback.CancelCallback)
                That(net.Sites.Count == 0 && !log.Events.Any(e => e.Phase == Phase.ConfigureRoute));
            if (callback.Rejected || callback.CancelCallback)
                return;
            var details = log.Events.Single(e => e.Phase == Phase.AuthorizeRoute).Channel;
            That(details is { Step: ChannelStep.Route, MobileReady: true, ConfigurationReceived: true });
            That(details?.BluetoothAdvertised == radio.LocalBluetoothAddress.HasValue);
            That(details?.BluetoothInner == (mode == "open-br-inner"));
            That(details?.WifiMacChanged == (wifi.Joined.Mac != Previous.Mac));
            That(details?.EndpointReuseAdvertised == !bluetoothStart);
            That(details?.AssociatedClientSelected == callback.LiveInvitation);
            That(details?.InitialLifetimeMs.HasValue == details?.InitialClosed);
            if (callback.BeforeCloseAck)
                That(details?.EarlyCallback == ListenerWait.Ready);
            That(details?.Owner == callback.ExpectedOwner);
            if (mode == "open-br-redacted")
                That(!paired.ClientNode.TryGetProperty("BT_MAC", out _) && !p2p.ClientNode.TryGetProperty("BT_MAC", out _));
            That(details?.User == (data == null ? ChannelPath.Wifi : ChannelPath.Bluetooth));
            That(details?.Signal == (proxy != null ? ChannelPath.Bluetooth : ChannelPath.Wifi));
            if (callback.Initial is { } firstApplication)
                That(details?.Initial == ChannelPath.Bluetooth && details?.InitialAccepted == !firstApplication.NoStatus &&
                    details?.InitialDataReceived == !firstApplication.NoStatus && details?.InitialClosed == firstApplication.Closes);
            else
                That(details?.Initial == ChannelPath.Wifi);
            if (callback.CrossedInitial)
                That(details?.Incoming == IncomingOpen.Tcp);
            if (callback.Bluetooth || callback.Wifi)
            {
                var path = callback.Bluetooth ? ChannelPath.Bluetooth : ChannelPath.Wifi;
                That(details?.Endpoint == path);
                if (callback.OwnerReturn)
                {
                    That(details is { GroupMismatch: true, InitialDataReceived: false } &&
                        details.Value.Reuse == (callback.FollowupReuse ? path : ChannelPath.None) &&
                        details.Value.GroupRequest == path);
                }
                else if (callback.PortOnly)
                    That(details?.Reuse == ChannelPath.None);
                else
                    That(details?.Reuse == (callback.TwoUses ? ChannelPath.Both : path));
            }
            if (callback.Close || callback.DelayMs > 0)
                That(details?.InitialAccepted == !(callback.SelectFromLedger || callback.OwnerReturn) && details?.InitialClosed == callback.Close);
            if (callback.CloseAfterSignal)
            {
                var signal = log.Events.FindIndex(x => x.Channel?.Step == ChannelStep.Capability);
                var closed = log.Events.FindIndex(x => x.Channel?.InitialClosed == true);
                That(signal >= 0 && closed > signal);
                That(details is { InitialAccepted: false, InitialClosed: true, InitialDataReceived: false });
            }
            if (callback.SelectFromLedger)
            {
                That(details is { Incoming: IncomingOpen.Tcp, Endpoint: ChannelPath.None, Reuse: ChannelPath.None, InitialDataReceived: false });
                That(details?.ReusedEndpoint == (callback.CachedAuth != null));
                That(paired.ClientNode.GetProperty("P2P_ROLE").GetInt32() == 0);
                That(p2p.ClientNode.GetProperty("P2P_ROLE").GetInt32() == 8);
                if (radio.LocalBluetoothAddress == null)
                {
                    That(!paired.ClientNode.TryGetProperty("BT_MAC", out _) && !p2p.ClientNode.TryGetProperty("BT_MAC", out _));
                    That(paired.ClientNode.GetProperty("NEW_CONN_CAP").GetInt32() == 1 << 3);
                }
                foreach (string field in new[] { "NETWORK_ID", "NEW_CONN_CAP", "STATIC_NET_CAP", "FEATURE", "TRANSPORT_PROTOCOL" })
                    That(JsonElement.DeepEquals(p2p.ClientNode.GetProperty(field), paired.ClientNode.GetProperty(field)));
            }
            That(net.Sites.Count == 2 && net.ObservedSource!.Equals(Client));
            That(paired.ReceivedCompressed && paired.SentCompressed && p2p.ReceivedCompressed && p2p.SentCompressed);
            foreach (var link in Enum.GetValues<AuthLink>())
                That(log.Events.Any(e => e.Auth is { Step: AuthStep.Verified, NodeCompressed: true, PeerVersion: 3 } a &&
                    a.Link == link && a.CertificateRequested == (link == AuthLink.Bluetooth || p2p.RequestCertificate)));
            List<Phase> steps = [Phase.Preflight];
            if (early)
                steps.Add(Phase.AuthorizeAhead);
            steps.AddRange([Phase.OpeningRadio, Phase.Authenticate, Phase.QueryGroup, Phase.AskGroup, Phase.Joining, Phase.Addressing]);
            if (darwin && !early)
                steps.Add(Phase.AuthorizeAddress);
            if (early || darwin)
                steps.Add(Phase.ApplyAddress);
            if (late)
                steps.AddRange([Phase.WaitingAddress, Phase.AuthorizeAddress]);
            steps.AddRange([Phase.ConfirmAddress, Phase.LinkAuthentication, Phase.OpenChannel, Phase.RequestMobile, Phase.AuthorizeRoute,
                Phase.ConfigureRoute, Phase.VerifyInternet, Phase.Online, Phase.Restoring]);
            if (callback.BeforeGroup)
            {
                steps.Remove(Phase.OpenChannel);
                steps.Insert(steps.IndexOf(Phase.Joining), Phase.OpenChannel);
                That(traces.Count(k => k == LinkEvent.ActivationWritten) == 1);
                That(traces.Count(k => k == LinkEvent.DeactivationWritten) == 1);
                That(traces.Count(k => k == LinkEvent.RouteApproved) == 1);
                That(traces.Count(k => k == LinkEvent.HttpsVerified) == 2);
                That(traces.Contains(LinkEvent.RecoveryCompleted));
                if (callback.SignalFirst)
                {
                    var observed = traces.ToList();
                    var milestones = new[] { LinkEvent.ProxyReplySent, LinkEvent.ActivationWritten,
                        LinkEvent.PhoneRoleRequest, LinkEvent.ClientRoleSent, LinkEvent.PhoneInvitation,
                        LinkEvent.MembershipSent, LinkEvent.LinkHandshakeSent, LinkEvent.ListenerPublished,
                        LinkEvent.CallbackReady, LinkEvent.RouteApproved, LinkEvent.RecoveryCompleted };
                    var indices = milestones.Select(e => observed.IndexOf(e)).ToArray();
                    That(indices.All(i => i >= 0) && indices.SequenceEqual(indices.Order()));
                }
            }
            That(log.Events.Select(e => e.Phase).Distinct().SequenceEqual(steps));
            That(wifi.ApplyCount == (darwin ? 3 : early || late ? 1 : 0) && wifi.Activations == (darwin ? 3 : early ? 1 : 0));
            That(wifi.Disposals == wifi.ApplyCount && (early || darwin ? wifi.Addresses.Count == 0 : wifi.Addresses.SequenceEqual(new[] { Client })));
            if (darwin)
                RouteTests.CheckReleased(wifi, log, early);
            That(log.Events.Single(e => e.Phase == Phase.ConfirmAddress).Address?.Source ==
                (early || darwin ? AddressSource.Temporary : mode == "dynamic" ? AddressSource.Dhcp : AddressSource.Proposed));
        }
        catch
        {
            lock (log.Events)
                Console.WriteLine("Stages " + string.Join(", ", log.Events.Select(x => x.Phase)));
            throw;
        }
        finally
        {
            stop.Cancel();
            timeout.Cancel();
            try
            {
                await Task.WhenAll(app, phone);
            }
            catch { }
            CryptographicOperations.ZeroMemory(original);
        }
    }
    private static void Write(byte[] packet, int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(offset), value);
    private static byte[] Message(ushort code, int size)
    {
        var p = new byte[size];
        Write(p, 12, 3);
        Write(p, 16, size - 20);
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(22), code);
        return p;
    }
    private static byte[] DataCall(byte[] setup, SyntheticPeer phone)
    {
        byte[] reply = Message(12001, 816);
        reply[20] = 2;
        Encoding.ASCII.GetBytes(phone.Client.Identity.DeviceId, reply.AsSpan(32, 64));
        Encoding.ASCII.GetBytes(phone.Own.DeviceId, reply.AsSpan(160, 64));
        Write(reply, 292, 520);
        Write(reply, 312, 1);
        Write(reply, 316, 2);
        Encoding.ASCII.GetBytes("IP", reply.AsSpan(320));
        Encoding.ASCII.GetBytes("test0", reply.AsSpan(400));
        Encoding.ASCII.GetBytes("10.1.1.9/24", reply.AsSpan(480));
        Encoding.ASCII.GetBytes(Resolver.ToString(), reply.AsSpan(560));
        setup.AsSpan(288, 4).CopyTo(reply.AsSpan(808, 4));
        return reply;
    }
    private static async Task<DirectByteSession> Open(TcpClient sender, IPAddress phoneAddress,
        TcpDirectProtocol.EndpointReply endpoint, SyntheticPeer phone, string session, CancellationToken token,
        TaskCompletionSource? requestSent = null, SyntheticPeer? reuse = null)
    {
        sender.Client.Bind(new IPEndPoint(phoneAddress, 0));
        await sender.ConnectAsync(endpoint.Address, endpoint.Port, token);
        sender.NoDelay = true;
        long sequence = P2pAuthSequence.New(P2pAuthRole.Server);
        var key = RandomNumberGenerator.GetBytes(32);
        var request = TcpDirectProtocol.CreateOpenRequest(phone.Own.SoftBusUuid, session, session, key, 100, 100);
        ConnectionFrame frame;
        if (reuse == null)
            frame = TcpDirectProtocol.CreateOpenFrame(phone.Key, phone.Sequence, P2pAuthRole.Server, sequence, request);
        else
        {
            // CONNECT_P2P_REUSE can select the paired BR authentication
            // context for this TCP connection. Verify the corresponding
            // reply flag and identity independently of the P2P validator.
            var json = System.Text.Json.Nodes.JsonNode.Parse(request)!;
            json["ROUTE_TYPE"] = 6;
            frame = new(6, sequence, 2, SoftBusSessionCipher.Encrypt(reuse.Key, reuse.Sequence,
                JsonSerializer.SerializeToUtf8Bytes(json)));
        }
        await P2pTcpAuthenticationServer.WriteAsync(sender.GetStream(), frame, token);
        requestSent?.TrySetResult();
        var response = await P2pTcpAuthenticationServer.ReadAsync(sender.GetStream(), token);
        int mtu;
        if (reuse == null)
            mtu = TcpDirectProtocol.ValidateOpenReply(response, phone.Key, phone.Sequence, P2pAuthRole.Server, sequence, phone.Client.Identity.SoftBusUuid);
        else
        {
            That(response.Module == 6 && response.Sequence == sequence && response.Flag == 3);
            var reply = SyntheticPeer.Read(SoftBusSessionCipher.Decrypt(reuse.Key, reuse.Sequence, response.Payload));
            That(reply.GetProperty("CODE").GetInt32() == 1 && reply.GetProperty("DEVICE_ID").GetString() == phone.Client.Identity.SoftBusUuid);
            mtu = reply.GetProperty("MTU_SIZE").GetInt32();
            That(mtu == 65535);
        }
        return new DirectByteSession(sender.GetStream(), new(session, key, mtu, 100, 100));
    }
    private static async Task<Task<DirectByteSession>> OpenBeforeReply(TcpClient sender, IPAddress phoneAddress,
        TcpDirectProtocol.EndpointReply endpoint, SyntheticPeer phone, string session, CancellationToken token)
    {
        // Two independent connections can deliver the open before the
        // corresponding approval. Confirm that it has actually left the sender.
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempt = Open(sender, phoneAddress, endpoint, phone, session, token, sent);
        await sent.Task.WaitAsync(token);
        await Task.Delay(120, token);
        That(!attempt.IsCompleted);
        return attempt;
    }
    private static async Task InitializeSignal(IApplicationByteSession signal, SyntheticPeer p, CallbackPhone? callback,
        NetworkStream? stream, CancellationToken token)
    {
        // Synthetic capability packet with modem zero, followed by RIL v201.
        byte[] cap = Convert.FromHexString("0000000000000000000000000100000040000000" +
            "003E013C000000000E0000000000000000000000010000000100000000000000" +
            "0100000000000000000000000000000000000000030000000100000003000000");
        await signal.SendAsync(cap, token);
        That((await signal.ReceiveAsync(token)).SequenceEqual(CapabilityNegotiation.CreateResponse(cap)));
        if (callback?.Silence?.Step == ChannelStep.Modem)
        {
            That(await stream!.ReadAsync(new byte[1], token) == 0);
            return;
        }
        byte[] Ril(short code, byte[] payload) => RilEnvelope.CreateInitialization(code, payload, p.Own.DeviceId, p.Client.Identity.DeviceId, 0);
        await signal.SendAsync(Ril(14023, [0]), token);
        That(RilEnvelope.ReadMessageId(await signal.ReceiveAsync(token)) == 14023);
        var init = new byte[72];
        init[66] = 201;
        init[67] = 101;
        init[68] = 201;
        await signal.SendAsync(Ril(4, init), token);
        That(RilEnvelope.ReadMessageId(await signal.ReceiveAsync(token)) == 4);
        init[65] = 1;
        await signal.SendAsync(Ril(4, init), token);
        byte[] status = Message(14005, 324);
        Write(status, 288, 32);
        Write(status, 316, 1);
        Write(status, 292, 1);
        Write(status, 296, 1);
        if (callback?.Silence?.Step == ChannelStep.Availability)
        {
            Write(status, 296, 0);
            await signal.SendAsync(status, token);
            That(await stream!.ReadAsync(new byte[1], token) == 0);
            return;
        }
        await signal.SendAsync(status, token);
    }
    private static async Task PhoneAsync(SyntheticPeer p, TcpListener auth, IPAddress host, IPAddress peer,
        Observer log, CancellationTokenSource stop, CancellationToken token, CallbackPhone? callback = null)
    {
        using var control = await auth.AcceptTcpClientAsync(token);
        control.NoDelay = true;
        var stream = control.GetStream();
        using var service = new TcpListener(peer, 0);
        service.Start(1);
        int remotePort = ((IPEndPoint)service.LocalEndpoint).Port;
        Task<TcpDirectProtocol.EndpointReply>? queued = null;
        await p.CompleteAsync(stream, token, callback?.BeforeCloseAck != true ? null : async () =>
        {
            queued = callback.NegotiateAsync(p, stream, remotePort, token);
            await callback.HoldCloseAck(token);
        });
        var early = queued != null ? await queued :
            callback?.Early == true ? await callback.NegotiateAsync(p, stream, remotePort, token) : null;
        if (callback != null)
        {
            var owner = SoftBusFrames.DecodeAuthentication((await P2pTcpAuthenticationServer.ReadAsync(stream, token)).Payload);
            That(owner.Module == 15 && owner.Flag == 0 && owner.DataType == WifiDirectNegotiation.ConnectionDataType);
            var query = SyntheticPeer.Read(SoftBusSessionCipher.Decrypt(p.Key, p.Sequence, owner.Payload));
            That(query.GetProperty("KEY_COMMAND_TYPE").GetInt32() == 30 && query.GetProperty("KEY_INTERFACE_NAME").ValueEquals("p2p0"));
            if (callback.OwnerCancelled)
                stop.Cancel();
            else if (!callback.OwnerSilent)
                await callback.OwnerReplyAsync(p, stream, token);
            if (callback.OwnerCancelled || callback.OwnerChanged && !callback.LateMismatch)
            {
                That(await stream.ReadAsync(new byte[1], token) == 0 && !service.Pending());
                return;
            }
        }
        async Task<TcpDirectProtocol.EndpointReply> ReceiveEndpoint()
        {
            var incoming = await P2pTcpAuthenticationServer.ReadAsync(stream, token);
            if (callback?.OwnerLate == true)
                await callback.OwnerReplyAsync(p, stream, token);
            var inner = SoftBusFrames.DecodeAuthentication(incoming.Payload);
            That(inner.Module == 16 && inner.Flag == 0);
            var endpoint = TcpDirectProtocol.ParseEndpointRequest(SoftBusSessionCipher.Decrypt(p.Key, p.Sequence, inner.Payload), host, peer);
            if (callback?.Silence?.Step == ChannelStep.Endpoint)
            {
                That(await stream.ReadAsync(new byte[1], token) == 0);
                return endpoint;
            }
            That(early == null || early == endpoint);
            var bytes = TcpDirectProtocol.CreateEndpointReply(peer, remotePort, 100);
            await P2pTcpAuthenticationServer.WriteAsync(stream, p.ServerFrame(WifiDirectNegotiation.ConnectionDataType, 16,
                SoftBusSessionCipher.Encrypt(p.Key, p.Sequence, bytes), inner.Sequence, 1), token);
            return endpoint;
        }
        var endpoint = callback?.BeforeGroup == true
            ? await callback.NegotiateAsync(p, stream, remotePort, token) : await ReceiveEndpoint();
        if (callback?.Silence?.Step == ChannelStep.Endpoint) return;
        using var sender = new TcpClient(AddressFamily.InterNetwork);
        var pendingSignal = callback?.CrossedInitial == true
            ? await OpenBeforeReply(sender, peer, endpoint, p, SessionProbe.SignalSession, token) : null;
        using var first = callback?.Initial == null ? await service.AcceptTcpClientAsync(token) : null;
        DirectByteSession? initial = null;
        // A TCP half-close and a callback on a different connection have
        // independent readers. Observe the specific order under test before
        // allowing the simulated phone to advance to its next operation.
        async Task Observe(ChannelStep step, bool closed)
        {
            while (true)
            {
                lock (log.Events)
                    if (log.Events.Any(x => x.Channel is { } c && c.Step == step && c.InitialClosed == closed))
                        return;
                await Task.Delay(5, token);
            }
        }
        if (callback?.Initial is { } bluetooth)
        {
            var proceed = callback.BeforeGroup || await bluetooth.OpenAsync(callback.Proxy, stop, token);
            That(!service.Pending());
            if (!proceed)
            {
                if (callback.LateMismatch)
                {
                    await callback.OwnerReplyAsync(p, stream, token);
                    That(await stream.ReadAsync(new byte[1], token).AsTask().WaitAsync(TimeSpan.FromSeconds(3)) == 0);
                    return;
                }
                if (!callback.CancelCallback)
                    That(await stream.ReadAsync(new byte[1], token) == 0);
                That(!service.Pending());
                return;
            }
            if (bluetooth.Closes && callback.Proxy == null)
                await Observe(ChannelStep.Signal, true);
            if (callback.OwnerReturn || callback.FreshEndpoint)
                That(await callback.NegotiateAsync(p, stream, remotePort, token) == endpoint);
        }
        else
        {
            var firstStream = first!.GetStream();
            var opening = await P2pTcpAuthenticationServer.ReadAsync(firstStream, token);
            var opened = TcpDirectProtocol.ParseIncomingOpen(opening, p.Key, p.Sequence, P2pAuthRole.Server,
                p.Client.Identity.SoftBusUuid, new HashSet<string> { SessionProbe.AutoSession });
            initial = new DirectByteSession(firstStream, opened);
            if (callback?.LateMismatch == true)
            {
                await callback.OwnerReplyAsync(p, stream, token);
                That(await firstStream.ReadAsync(new byte[1], token).AsTask().WaitAsync(TimeSpan.FromSeconds(3)) == 0);
                return;
            }
            if (callback?.Silence?.Step == ChannelStep.InitialReply)
            {
                That(await firstStream.ReadAsync(new byte[1], token) == 0);
                return;
            }
            await P2pTcpAuthenticationServer.WriteAsync(firstStream, TcpDirectProtocol.CreateOpenReply(p.Key,
                p.Sequence, P2pAuthRole.Server, opening.Sequence, p.Own.SoftBusUuid, 100, 100, opened.Mtu), token);
            if (callback?.PartialInitial == true)
            {
                byte[] packet = TcpDirectDataCodec.Encode(opened.ApplicationKey, 2, 0, new byte[38]);
                await firstStream.WriteAsync(packet.AsMemory(0, packet.Length - 1), token);
                first.Client.Shutdown(SocketShutdown.Send);
                That(await firstStream.ReadAsync(new byte[1], token) == 0);
                return;
            }
            if (callback != null)
            {
                var confirmed = await callback.PrepareAsync(p, stream, endpoint, remotePort, first, initial, token);
                That(confirmed == endpoint);
                endpoint = confirmed;
                if (callback.Close && !callback.Rejected)
                    await Observe(ChannelStep.Signal, true);
            }
            if (callback?.CancelCallback == true)
            {
                while (true)
                {
                    lock (log.Events)
                        if (log.Events.Any(x => x.Channel is { Step: ChannelStep.Signal, InitialAccepted: true }))
                            break;
                    await Task.Delay(10, token);
                }
                stop.Cancel();
            }
            if (callback?.Silence?.Step == ChannelStep.Signal || callback is { Hotspot: true } or { CancelCallback: true } or { Force: true })
            {
                That(await firstStream.ReadAsync(new byte[1], token) == 0);
                return;
            }
        }
        using var initialSession = initial;
        if (callback?.SelectFromLedger == true)
            That(callback.CanReturn());
        using var direct = callback?.Proxy == null
            ? await (pendingSignal ?? Open(sender, peer, endpoint, p, SessionProbe.SignalSession, token, reuse: callback?.CachedAuth)) : null;
        if (callback?.Proxy is { } proxy && callback.Initial?.Crossed != true && !callback.SignalFirst)
            await proxy.OpenAsync(token, callback.RetryOpen);
        IApplicationByteSession signal = direct ?? (IApplicationByteSession)callback!.Proxy!;
        if (callback?.CloseAfterSignal == true)
        {
            await Observe(ChannelStep.Capability, false);
            first!.Client.Shutdown(SocketShutdown.Send);
            await Observe(ChannelStep.Capability, true);
        }
        if (callback?.SignalFirst != true)
        {
            await InitializeSignal(signal, p, callback, stream, token);
            if (callback?.Silence?.Step is ChannelStep.Modem or ChannelStep.Availability) return;
        }
        if (callback?.SignalFirst != true)
            That((await signal.ReceiveAsync(token)).SequenceEqual(NetworkActivation.CreateRequest(true)));
        if (callback?.LateRefusal == true)
        {
            await CallbackPhone.InitialStatus(initial!, true, token);
            That((await signal.ReceiveAsync(token).WaitAsync(TimeSpan.FromSeconds(3), token))
                .SequenceEqual(NetworkActivation.CreateRequest(false)));
            return;
        }
        using var secondary = new TcpClient(AddressFamily.InterNetwork);
        var pendingUser = callback?.CrossedUser == true
            ? await OpenBeforeReply(secondary, peer, endpoint, p, SessionProbe.UserSession, token) : null;
        using var deferred = CancellationTokenSource.CreateLinkedTokenSource(token);
        var pendingBluetooth = callback?.CrossedBluetooth == true ? callback.Data!.OpenAsync(deferred.Token) : null;
        if (pendingBluetooth != null)
        {
            await Task.Delay(120, token);
            That(!pendingBluetooth.IsCompleted);
        }
        byte[] activation = Message(14026, 300);
        Write(activation, 288, 12);
        Write(activation, 292, 1);
        if (callback?.Decline == true)
        {
            Write(activation, 296, 9);
            await signal.SendAsync(activation, token);
            That((await signal.ReceiveAsync(token)).SequenceEqual(NetworkActivation.CreateRequest(false)));
            if (pendingUser != null)
                await RejectAsync<IOException>(() => pendingUser.WaitAsync(TimeSpan.FromSeconds(3), token));
            if (pendingBluetooth != null)
            {
                deferred.Cancel();
                await RejectAsync<OperationCanceledException>(() => pendingBluetooth);
            }
            return;
        }
        if (callback?.ExpireUser == true)
        {
            await RejectAsync<IOException>(() => pendingUser!.WaitAsync(TimeSpan.FromSeconds(3), token));
            pendingUser = null;
        }
        if (callback?.SignalFirst != true) await signal.SendAsync(activation, token);
        var setup = callback?.EarlySetup ?? await signal.ReceiveAsync(token);
        That(BinaryPrimitives.ReadUInt16LittleEndian(setup.AsSpan(22)) == 5501);
        var call = DataCall(setup, p);
        if (callback?.InvalidConfig == true)
        {
            Write(call, 316, 0);
            await signal.SendAsync(call, token);
            That((await signal.ReceiveAsync(token)).SequenceEqual(NetworkActivation.CreateRequest(false)));
            return;
        }
        if (callback?.UserFirst != true)
            await signal.SendAsync(call, token);
        if (callback?.Silence?.Step == ChannelStep.User)
        {
            That((await signal.ReceiveAsync(token)).SequenceEqual(NetworkActivation.CreateRequest(false)));
            return;
        }
        using var retryUser = callback?.ExpireUser == true ? new TcpClient(AddressFamily.InterNetwork) : null;
        using var directUser = callback?.Data == null
            ? await (pendingUser ?? Open(retryUser ?? secondary, peer, endpoint, p, SessionProbe.UserSession, token, reuse: callback?.CachedAuth)) : null;
        if (callback?.Data is { } data)
            await (pendingBluetooth ?? data.OpenAsync(token, callback.RetryOpen));
        IApplicationByteSession user = directUser ?? (IApplicationByteSession)callback!.Data!;
        if (callback?.UserFirst == true)
        {
            while (true)
            {
                lock (log.Events)
                    if (log.Events.Any(x => x.Phase == Phase.RequestMobile))
                    {
                        That(!log.Events.Any(x => x.Phase == Phase.AuthorizeRoute));
                        break;
                    }
                await Task.Delay(10, token);
            }
            if (callback.Silence?.Step == ChannelStep.Configuration)
            {
                That((await signal.ReceiveAsync(token)).SequenceEqual(NetworkActivation.CreateRequest(false)));
                return;
            }
            await signal.SendAsync(call, token);
        }
        var route = await signal.ReceiveAsync(token);
        That(route.SequenceEqual(PeerRouteConfiguration.CreateRequest(Client)));
        if (callback?.Silence?.Step == ChannelStep.Route)
        {
            That((await signal.ReceiveAsync(token)).SequenceEqual(NetworkActivation.CreateRequest(false)));
            return;
        }
        var response = Message(0, 94);
        response[20] = 1;
        var localLedger = BrNodeInfoCodec.CreateOwnNodeInfo(p.Client.Identity.DeviceId).NetworkId;
        Encoding.ASCII.GetBytes(localLedger.AsSpan(0, 63), response.AsSpan(22, 63));
        await user.SendAsync(response, token);
        while (true)
        {
            lock (log.Events)
                if (log.Events.Any(x => x.Phase == Phase.Online))
                    break;
            await Task.Delay(10, token);
        }
        if (callback?.Initial != null) That(!service.Pending());
        stop.Cancel();
        var off = await signal.ReceiveAsync(token);
        That(off.SequenceEqual(NetworkActivation.CreateRequest(false)));
    }
    private static async Task Run(bool overlap)
    {
        bool publishedEarly = false;
        var ips = NetworkInterface.GetAllNetworkInterfaces().Where(x => x.OperationalStatus == OperationalStatus.Up)
            .SelectMany(x => x.GetIPProperties().UnicastAddresses.Select(i => i.Address))
            .Where(x => x.AddressFamily == AddressFamily.InterNetwork && WifiFacts.PrivateHost(x))
            .Distinct().Take(2).ToArray();
        if (ips.Length < 2)
            throw new Exception("Integration requires two private IPv4 addresses on this machine.");
        IPAddress host = ips[0], peer = ips[1];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        using var paired = new SyntheticPeer();
        using var p2p = new SyntheticPeer(paired);
        using var radio = paired.Attach();
        var platform = new TestStation();
        var vault = new MemoryVault();
        var log = new Observer();
        var net = new SyntheticInternet();
        var cell = new CellularSession(new(net), log);

        async Task<object> StartSharingAsync(AuthenticatedSessionContext br, BrSessionInbox inbox, TcpListener business,
            P2pAuthenticatedContext authenticated, StationLink link, CancellationToken t)
        {
            if (!overlap)
                return await new LinkSession(501, cell, log).RunBusinessAsync(br, inbox, business, authenticated, link, t);

            // Freeze the control reader exactly between parsing a valid
            // data call and delivering its notification. A simultaneous
            // user channel must still wait for publication.
            var notifying = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var inspected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var progress = new ChannelProgress(log);
            progress.Start();
            var sharing = new PairedSharingSession(br, inbox, business, 501, true, async (_, network, token) =>
            {
                await notifying.Task.WaitAsync(token);
                var ready = network.WaitForConfigurationAsync(token);
                publishedEarly = ready.IsCompleted;
                inspected.TrySetResult();
                await ready;
                await cell.RunAsync(link, network, token, progress);
            }, link.NegotiatedMac, link.OwnsControlAddress)
            {
                WaitForApproval = true,
                StopOnMobileFailure = true,
                Progress = change =>
                {
                    if (change == SharingEvent.ConfigurationReceived)
                    {
                        notifying.TrySetResult();
                        inspected.Task.Wait(t);
                    }
                    progress.Record(change);
                }
            };
            return await sharing.RunAsync(authenticated, t);
        }

        using var listener = new TcpListener(peer, 0);
        listener.Start(1);
        var remote = PhoneAsync(p2p, listener, host, peer, log, stop, timeout.Token);
        var run = new PairedProtocol().VerifyAsync(radio, paired.Client, async (br, ct) =>
        {
            radio.Sent = frame =>
            {
                var auth = SoftBusFrames.DecodeAuthentication(frame.Payload);
                var cmd = SyntheticPeer.Read(SoftBusSessionCipher.Decrypt(paired.Key, paired.Sequence, auth.Payload)).GetProperty("KEY_COMMAND_TYPE").GetInt32();
                if (cmd == 5)
                    return;
                byte[] json = cmd == 30 ? JsonSerializer.SerializeToUtf8Bytes(new
                {
                    KEY_COMMAND_TYPE = 31,
                    KEY_MAC = Peer,
                    KEY_GC_IP = ""
                }) :
                    JsonSerializer.SerializeToUtf8Bytes(Make());
                radio.Incoming.Writer.TryWrite(paired.ServerFrame(WifiDirectNegotiation.ConnectionDataType, 15, SoftBusSessionCipher.Encrypt(paired.Key, paired.Sequence, json), 1));
            };
            await new PhoneGroup(br, log).RunAsync(Local, Previous.Frequency, (offer, inbox, life) =>
                new StationManager(platform, new(vault)).UseAsync(Previous, offer, false, log, async (link, active) =>
                {
                    using var client = new TcpClient(AddressFamily.InterNetwork);
                    client.Client.Bind(new IPEndPoint(host, 0));
                    await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, active);
                    using var business = new TcpListener(host, 0);
                    business.Start(4);
                    var services = LocalP2pServiceProfile.FromClientConnection(client, business, link.Mac);
                    var info = BrNodeInfoCodec.CreateOwnNodeInfo(br.Own.DeviceId, ownBluetoothAddress: radio.LocalBluetoothAddress, p2pServices: services);
                    await P2pTcpAuthenticationClient.RunAsync(client.GetStream(), br.Own, paired.Client.Binding, br.PeerUuid, info.Payload,
                        host, peer, link.Mac, Peer, active, (authenticated, t) =>
                            StartSharingAsync(br, inbox, business, authenticated, link, t));
                }, life), ct);
        }, stop.Token);
        try
        {
            var first = await Task.WhenAny(remote, run);
            if (first == run && !stop.IsCancellationRequested)
                await run;
            await remote;
            await RejectAsync<OperationCanceledException>(() => run);
            That(log.Events.Any(x => x.Phase == Phase.Online) && log.Events[^1].Phase == Phase.Restoring);
            That(net.Sites.Count == 2 && platform.Now == Previous && vault.Data.Count == 0);
            That(!publishedEarly);
            That(log.Events.Single(e => e.Phase == Phase.AuthorizeRoute).Channel is
                { Step: ChannelStep.Route, MobileReady: true, ConfigurationReceived: true });
        }
        catch
        {
            lock (log.Events)
                Console.WriteLine("Stages " + string.Join(", ", log.Events.Select(x => x.Phase)));
            throw;
        }
        finally
        {
            stop.Cancel();
            timeout.Cancel();
            try
            {
                await Task.WhenAll(run, remote);
            }
            catch { }
        }
    }
}
