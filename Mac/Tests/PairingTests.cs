using HwCommShare.Independent.Protocol;

// Only a scripted, local DM peer. Never contacts a Bluetooth device.
internal static class PairingTests
{
    private enum Consent
    {
        Accept, Renew, Refuse, Mismatch, RequireAccount, InvalidIdentity
    }
    private static readonly string DeviceId = new('B', 64);
    private static TestRadio SetUp(Consent consent, BindingFixture? exchange = null)
    {
        var radio = new TestRadio();
        long seq = 1;
        bool first = true;
        radio.Sent = outer =>
        {
            That(outer.Module == 13);
            var packet = DeviceManagerProtocol.Parse(outer.Payload);
            using var message = DeviceManagerProtocol.ParsePlainJson(packet);
            var json = message.RootElement;
            void Send(object body, bool ack = false, short from = 44)
            {
                byte[] bytes = DeviceManagerProtocol.CreatePlainData(from, packet.SenderChannelId, JsonSerializer.SerializeToUtf8Bytes(body));
                if (ack)
                    bytes[0] = 0x12;
                That(radio.Incoming.Writer.TryWrite(new(13, seq, 3, bytes)));
                seq += 2;
            }
            if (packet.Type == 1)
            {
                var session = json.GetProperty("DST_BUS_NAME").GetString();
                if (first)
                {
                    That(session == DeviceManagerProtocol.ResidentSession);
                    Send(new
                    {
                        IDENTITY = json.GetProperty("IDENTITY").GetString()
                    }, true);
                    first = false;
                }
                else
                {
                    That(session == HiChainPakeV1Client.GroupSession);
                    if (exchange == null)
                        Send(new
                        {
                            ERR_CODE = 41
                        }, true);
                    else
                        Send(new
                        {
                            IDENTITY = json.GetProperty("IDENTITY").GetString()
                        }, true, 45);
                }
                return;
            }
            if (packet.ReceiverChannelId == 45 && exchange != null)
            {
                That(packet.Type == 0);
                Send(exchange.Exchange(json), false, 45);
                return;
            }
            That(packet.Type == 0 && packet.ReceiverChannelId == 44);
            if (json.GetProperty("MSG_TYPE").GetInt32() == 104 && exchange != null)
            {
                exchange.Finish(json);
                radio.Incoming.Writer.TryComplete();
                return;
            }
            if (json.GetProperty("MSG_TYPE").GetInt32() == 80)
            {
                That(!json.GetProperty("authed").GetBoolean() && !json.GetProperty("haveCredential").GetBoolean());
                Send(new
                {
                    MSG_TYPE = 90,
                    AUTHTYPE = 1,
                    REPLY = consent == Consent.Renew ? -20021 : -20022,
                    bindLevel = 0,
                    CRYPTOSUPPORT = false,
                    LOCALDEVICEID = DeviceId,
                    IDENTICALACCOUNT = consent == Consent.RequireAccount
                });
                return;
            }
            That(json.GetProperty("MSG_TYPE").GetInt32() == 100 && json.GetProperty("IS_SHOW_DIALOG").GetBoolean());
            That(json.GetProperty("DEVICEID").GetString() == DeviceId);
            Send(new
            {
                MSG_TYPE = 200,
                REPLY = consent == Consent.Refuse ? -1 : 0,
                TOKEN = consent == Consent.Mismatch ? "invalid" : json.GetProperty("TOKEN").GetString(),
                REQUESTID = "101203",
                groupId = "synthetic",
                GROUPNAME = "test",
                DEVICEID = consent == Consent.InvalidIdentity ? new string('A', 64) : DeviceId
            });
        };
        return radio;
    }
    // Exercise MobileClient's real save boundary. The second radio is a fresh instance,
    // reopened by the same ephemeral phone that displayed the PIN.
    private sealed class PairingRadio(BindingFixture phone, Action<SyntheticPeer> configure)
        : IRadio, ITrustProtocol, IDisposable
    {
        private readonly PairedProtocol protocol = new();
        private readonly TestRadio first = SetUp(Consent.Accept, phone);
        private TestRadio? second;
        private SyntheticPeer? remote;
        internal bool Done => first.Disposed && second is { Disposed: true, Pending: 0 }
            && remote!.Client.Binding.OwnEd25519Seed.All(x => x == 0);
        public Task<IReadOnlyList<Phone>> DiscoverAsync(DiscoveryMode mode, Action<Phone> found, CancellationToken token)
            => throw new InvalidOperationException();
        public Task<IRfcommTransport> ConnectAsync(Phone device, CancellationToken token, IFeedback? feedback = null)
        {
            That(device == Fixture.Phone && second == null);
            if (!first.Disposed)
                return Task.FromResult<IRfcommTransport>(first);
            That(phone.Finished && remote != null);
            return Task.FromResult<IRfcommTransport>(second = remote!.Attach());
        }
        public async Task<IndependentBinding> PairAsync(IRfcommTransport transport, LocalIdentity identity, IFeedback ui, CancellationToken token)
        {
            That(transport == first);
            var binding = await protocol.PairAsync(transport, identity, ui, token);
            remote = phone.Reopen(new PairProfile(Fixture.Phone, identity, binding)).Modern();
            configure(remote);
            return binding;
        }
        public Task VerifyAsync(IRfcommTransport transport, PairProfile profile,
            Func<AuthenticatedSessionContext, CancellationToken, Task>? next, CancellationToken token, IFeedback? feedback = null,
            string? preparedClientMac = null)
        {
            That(transport == second && first.Disposed && next == null && preparedClientMac == null);
            return protocol.VerifyAsync(transport, profile, next, token, feedback);
        }
        public void Dispose()
        {
            remote?.Dispose();
            first.Dispose();
            second?.Dispose();
        }
    }

    private static async Task SaveAfterProof(Fault expected)
    {
        using var phone = new BindingFixture(DeviceId);
        using var radio = new PairingRadio(phone, peer =>
        {
            if (expected == Fault.PeerRejected)
                peer.RejectProof = true;
            if (expected == Fault.NodeValidation)
                peer.ChangeNode = obj => obj["ACCOUNT_ID"] = 12;
        });
        var vault = new MemoryVault();
        var registry = new Registry(vault);
        using var prior = Fixture.Pair();
        registry.SaveProfile(prior);
        byte[] saved = vault.Data[Slot.Profile].ToArray();
        var client = new MobileClient(registry, radio, radio, new TestStation(), new(new SyntheticInternet()), 501, 0);
        var pin = phone.ShowPin();
        var log = new Observer { Pin = _ => Task.FromResult(pin) };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(7));
        var operation = client.PairAsync(Fixture.Phone, log, deadline.Token);
        if (expected == Fault.None)
        {
            await operation;
            That(log.Events.Last().Auth is { Step: AuthStep.Verified, CertificateRequested: true, NodeCompressed: true });
            using var current = registry.ReadProfile();
            That(current!.Binding.PeerConnDeviceId == DeviceId && !current.Binding.OwnEd25519Seed.All(x => x == 0));
            That(!vault.Data[Slot.Profile].SequenceEqual(saved));
        }
        else
        {
            var failure = await RejectAsync<ShareException>(() => operation);
            That(failure.Fault == expected && vault.Data[Slot.Profile].SequenceEqual(saved));
            That(!log.Events.Any(x => x.Auth?.Step == AuthStep.Verified));
        }
        That(phone.Finished && radio.Done && pin.All(x => x == 0));
        CryptographicOperations.ZeroMemory(saved);
    }
    internal static void Add()
    {
        Case("Pairing / consent through BR reauthentication to verified profile save", () => SaveAfterProof(Fault.None));
        Case("Pairing / phone denial after PIN keeps the previous profile byte-for-byte", () => SaveAfterProof(Fault.PeerRejected));
        Case("Pairing / mismatched device information after PIN cannot replace trust", () => SaveAfterProof(Fault.NodeValidation));
        Case("Pairing / fresh six-digit consent, signed binding and independent BR reconnect", async () =>
        {
            using var phone = new BindingFixture(DeviceId);
            using var radio = SetUp(Consent.Accept, phone);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var ui = new Observer { Pin = _ => Task.FromResult(phone.ShowPin()) };
            var protocol = new PairedProtocol();
            var identity = Fixture.Identity();
            using var binding = await protocol.PairAsync(radio, identity, ui, deadline.Token);
            That(phone.Finished && radio.Pending == 0 && ui.Events.Any(x => x.Phase == Phase.PairProof));
            using var profile = new PairProfile(Fixture.Phone, identity, binding);
            using var next = phone.Reopen(profile);
            using var retry = next.Attach();
            await protocol.VerifyAsync(retry, profile, null, deadline.Token);
            That(next.Confirmed && retry.Pending == 0);
        });
        Case("Pairing / only an explicit fresh phone confirmation can open the PIN entry", async () =>
        {
            foreach (var choice in new[] { Consent.Refuse, Consent.Mismatch, Consent.RequireAccount, Consent.InvalidIdentity })
            {
                using var radio = SetUp(choice);
                var ui = new Observer();
                var error = await RejectAsync<ShareException>(() => new PairedProtocol().PairAsync(radio, Fixture.Identity(), ui, default));
                That(error.Fault == (choice switch
                {
                    Consent.RequireAccount => Fault.AdditionalProof,
                    Consent.InvalidIdentity => Fault.PairValidation,
                    _ => Fault.PairRefused
                }));
                That(!ui.Events.Any(e => e.Phase == Phase.EnterPin) && radio.Pending == 0);
            }
        });
        Case("Pairing / fresh and renewal prompts cancel without hanging the BR reader", async () =>
        {
            foreach (var choice in new[] { Consent.Accept, Consent.Renew })
            {
                using var radio = SetUp(choice);
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                var ui = new Observer { Pin = async token => { await Task.Delay(Timeout.Infinite, token); return []; } };
                var task = new PairedProtocol().PairAsync(radio, Fixture.Identity(), ui, stop.Token);
                That(ui.Events[^1].Phase == Phase.EnterPin && radio.Pending == 1);
                stop.Cancel();
                await RejectAsync<OperationCanceledException>(() => task);
                That(radio.Pending == 0 && radio.Written.Count == 3);
            }
        });
        Case("Pairing / input cleared after validation and no saved trust on failed group opening", async () =>
        {
            foreach (string value in new[] { "012345", "12345", "12345x", "1234567" })
            {
                using var radio = SetUp(Consent.Accept);
                var pin = Encoding.ASCII.GetBytes(value);
                var ui = new Observer { Pin = _ => Task.FromResult(pin) };
                var error = await RejectAsync<ShareException>(() => new PairedProtocol().PairAsync(radio, Fixture.Identity(), ui, default));
                bool valid = value == "012345";
                That(error.Fault == (valid ? Fault.PairRefused : Fault.PairValidation));
                That(radio.Written.Count == (valid ? 4 : 3) && radio.Pending == 0 && pin.All(x => x == 0));
                That(ui.Events.Any(x => x.Phase == Phase.PairProof) == valid);
            }
        });
    }
}
