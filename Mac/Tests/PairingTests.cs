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
    internal static void Add()
    {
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
