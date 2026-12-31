// SPDX-License-Identifier: LicenseRef-MITNC-1.1
// Rights-Reserved: TDM reserved under EU 2019/790 Art. 4(3), subject to LICENSE
using System.Text.Json.Nodes;
using HwCommShare.Independent.Protocol;
using static GroupTests;

internal static class PhoneInvitationTests
{
    internal static JsonObject Roles() => new()
    {
        ["KEY_VERSION"] = 2, ["KEY_COMMAND_TYPE"] = 8, ["KEY_CONTENT_TYPE"] = 2, ["KEY_ROLE"] = 5,
        ["KEY_EXPECTED_ROLE"] = 3, ["KEY_MAC"] = Peer, ["KEY_GC_MAC"] = Peer,
        ["KEY_GO_MAC"] = "", ["KEY_STATION_FREQUENCY"] = 5220, ["KEY_BRIDGE_SUPPORTED"] = false
    };

    internal static void Add()
    {
        Test("Invitation / client-only response never claims a group or a client IP", () =>
        {
            foreach (int role in new[] { 1, 2, 3, 5 })
            {
                var input = Roles();
                input["KEY_EXPECTED_ROLE"] = role;
                var reply = SyntheticPeer.Read(GroupCodec.ClientResponse(JsonSerializer.SerializeToElement(input), Peer, Local, 5220));
                That(reply.GetProperty("KEY_COMMAND_TYPE").GetInt32() == 9 && reply.GetProperty("KEY_CONTENT_TYPE").GetInt32() == 2);
                That(reply.GetProperty("KEY_MAC").ValueEquals(Local) && reply.GetProperty("KEY_GC_MAC").ValueEquals(Local));
                That(reply.GetProperty("KEY_GO_MAC").ValueEquals(Peer) && reply.GetProperty("KEY_IP").ValueEquals(""));
                That(!reply.TryGetProperty("KEY_GROUP_CONFIG", out _) && !reply.TryGetProperty("KEY_RESULT", out _));
            }
            That(GroupCodec.ReadInvitation(JsonSerializer.SerializeToElement(OwnerRequest()), Peer, Local) == Sample);
        });
        Test("Invitation / reject changed group identities, role, bridge, result and destination before association", () =>
        {
            foreach (var (field, value) in new (string, JsonNode)[] { ("KEY_MAC", Base), ("KEY_GC_MAC", Base),
                ("KEY_COMMAND_TYPE", 9), ("KEY_VERSION", 3), ("KEY_ROLE", 4), ("KEY_EXPECTED_ROLE", 7),
                ("KEY_BRIDGE_SUPPORTED", true), ("KEY_RESULT", 0) })
            {
                var request = Roles();
                request[field] = value.DeepClone();
                Reject<ShareException>(() => GroupCodec.ClientResponse(JsonSerializer.SerializeToElement(request), Peer, Local, 2412));
                var offer = OwnerRequest();
                offer[field] = value.DeepClone();
                Reject<ShareException>(() => GroupCodec.ReadInvitation(JsonSerializer.SerializeToElement(offer), Peer, Local));
                var reason = GroupCodec.InvitationFailure(JsonSerializer.SerializeToElement(offer), Peer, Local);
                That(reason == field switch
                {
                    "KEY_MAC" => LinkEvent.InvitationPeerMismatch,
                    "KEY_GC_MAC" => LinkEvent.InvitationTargetMismatch,
                    "KEY_VERSION" => LinkEvent.InvitationVersionMismatch,
                    "KEY_BRIDGE_SUPPORTED" => LinkEvent.InvitationBridge,
                    "KEY_RESULT" => LinkEvent.InvitationRejected,
                    "KEY_ROLE" or "KEY_EXPECTED_ROLE" => LinkEvent.InvitationRoleMismatch,
                    _ => LinkEvent.InitialInvitationInvalid
                });
            }
            var other = OwnerRequest();
            other["KEY_IP"] = Client.ToString();
            Reject<ShareException>(() => GroupCodec.ReadInvitation(JsonSerializer.SerializeToElement(other), Peer, Local));
        });
        foreach (var mode in new[] { "roles", "direct", "crossed", "decline", "wrong", "no-offer", "cancel",
            "signal", "wrong-signal", "wrong-source", "early-user" })
            Case("Invitation / one verified Bluetooth open before any group, " + mode, () => Exercise(mode));
    }

    private static async Task Exercise(string mode)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        using var radio = new TestRadio();
        var own = Fixture.Identity();
        var phone = Fixture.Identity();
        var key = RandomNumberGenerator.GetBytes(32);
        var node = BrNodeInfoCodec.CreateOwnNodeInfo(own.DeviceId);
        var context = new AuthenticatedSessionContext(radio, own, phone.DeviceId, phone.SoftBusUuid, new('b', 64),
            8, key, node.Payload, new(), null);
        var observer = new Observer();
        var group = new PhoneGroup(context, observer, 501);
        List<string> order = [];
        int opens = 0, associations = 0;
        long sequence = 1;
        void Deliver(object json)
        {
            byte[] body = SoftBusSessionCipher.Encrypt(key, 8, JsonSerializer.SerializeToUtf8Bytes(json));
            long next = sequence;
            sequence += 2;
            That(radio.Incoming.Writer.TryWrite(new(14, next, 3, SoftBusFrames.EncodeAuthentication(
                new(WifiDirectNegotiation.ConnectionDataType, 15, next, 0, body)))));
        }
        void Post(byte[] bytes) => That(radio.Incoming.Writer.TryWrite(new(13, 11, 3, bytes)));
        radio.Sent = frame =>
        {
            if (frame.Module == 13)
            {
                var packet = DeviceManagerProtocol.Parse(frame.Payload);
                if (packet.Type == 2)
                {
                    That(mode == "signal" && associations == 0);
                    order.Add("signal");
                    Deliver(Roles());
                    return;
                }
                if (packet.Type != 1) return;
                order.Add("open");
                That(++opens == 1 && associations == 0);
                using var plain = AuthenticatedProxyProtocol.DecryptControl(packet, key, 8);
                var incoming = AuthenticatedProxyProtocol.ParseIncomingHandshake(packet, plain.RootElement, own.SoftBusUuid, SessionProbe.AutoSession);
                if (mode == "decline")
                {
                    var refusal = AuthenticatedProxyProtocol.CreateControl(3, 21, incoming.PeerChannelId, incoming.Identity, key, 8);
                    var report = JsonSerializer.SerializeToUtf8Bytes(new { IDENTITY = incoming.Identity, ERR_CODE = -11 });
                    Post([.. refusal[..8], .. SoftBusSessionCipher.Encrypt(key, 8, [.. report, 0])]);
                    return;
                }
                if (mode == "crossed") Deliver(OwnerRequest());
                Post(AuthenticatedProxyProtocol.CreateHandshakeAck(21, incoming, mode == "wrong" ? new string('0', 64) :
                    phone.SoftBusUuid, "test", 1, key, 8, 1));
                if (mode == "roles") { Deliver(Roles()); Deliver(Roles()); }
                if (mode is "direct" or "wrong") Deliver(OwnerRequest());
                if (mode == "cancel") stop.Cancel();
                if (mode is "signal" or "wrong-signal" or "wrong-source" or "early-user")
                {
                    string name = mode == "early-user" ? SessionProbe.UserSession : SessionProbe.SignalSession;
                    Post(AuthenticatedProxyProtocol.CreateHandshake(37, Guid.NewGuid().ToString("N"),
                        mode == "wrong-signal" ? new string('0',64) : phone.SoftBusUuid, "fixture",
                        mode == "wrong-source" ? "other.fixture" : name, name, RandomNumberGenerator.GetBytes(32),
                        key, 8, 1, 1, AuthenticatedProxyProtocol.ByteBusinessType));
                }
                return;
            }
            var inner = SoftBusFrames.DecodeAuthentication(frame.Payload);
            var data = SyntheticPeer.Read(SoftBusSessionCipher.Decrypt(key, 8, inner.Payload));
            int cmd = data.GetProperty("KEY_COMMAND_TYPE").GetInt32();
            if (cmd == 30)
            {
                order.Add("query");
                Deliver(new { KEY_COMMAND_TYPE = 31, KEY_MAC = Peer, KEY_GC_IP = "" });
            }
            else if (cmd == 9 && data.GetProperty("KEY_CONTENT_TYPE").GetInt32() == 2)
            {
                order.Add("client");
                That(associations == 0);
                Deliver(OwnerRequest());
            }
            else if (cmd == 9)
            {
                order.Add("member");
                That(associations == 1 && data.GetProperty("KEY_RESULT").GetInt32() == 0);
                That(data.GetProperty("KEY_MAC").ValueEquals(Local) && data.GetProperty("KEY_IP").ValueEquals(Client.ToString()));
            }
            else if (cmd == 5) order.Add("release");
            else throw new Exception("Unexpected outgoing group request.");
        };
        var run = group.RunAsync(Local, 5220, async (offer, _, token) =>
        {
            That(offer == Sample && group.Opening!.Proxy.InitialOpen.IsCompletedSuccessfully && ++associations == 1);
            order.Add("station");
            if (mode == "signal")
            {
                // The phone can issue its invitation from inside the ACK
                // write before the signal handler resumes on another thread.
                That(await group.Opening!.Decision.WaitAsync(token) == null && !group.Opening.Attached);
                That(!group.Opening.Modem.CanAdmit(SessionProbe.UserSession));
            }
            var wifi = new TestStation { Now = TestStation.Active };
            var link = new StationLink(wifi, TestStation.Active, offer, false, Local);
            await link.PrepareAsync([], null, observer, token);
            await group.ConfirmMembershipAsync(link, token);
            await RejectAsync<ShareException>(() => group.ConfirmMembershipAsync(link, token));
        }, stop.Token, offerLimitMs: mode is "no-offer" or "wrong-signal" or "wrong-source" or "early-user" ? 300 : 2000);
        if (mode == "signal")
        {
            await run;
            That(order.SequenceEqual(new[] { "query", "open", "signal", "client", "station", "member", "release" }));
        }
        else if (mode is "roles" or "direct" or "crossed")
        {
            await run;
            That(order.SequenceEqual(mode == "roles" ? ["query","open","client","station","member","release"] :
                new[] { "query","open","station","member","release" }));
        }
        else
        {
            if (mode == "cancel") await RejectAsync<OperationCanceledException>(() => run);
            else
            {
                var err = await RejectAsync<ShareException>(() => run);
                That(mode switch
                {
                    "decline" => err is { Fault: Fault.MobileDeclined, PeerCode: -11, Channel.Refusal: RefusalSource.BluetoothOpen },
                    "no-offer" or "early-user" => err.Fault == Fault.SignalTimeout,
                    "wrong-signal" or "wrong-source" => err.Fault == Fault.SignalProfile,
                    _ => err.Fault == Fault.DataChannel
                });
            }
            That(associations == 0 && !order.Contains("member"));
        }
        That(opens == 1 && radio.Pending == 0);
        That(group.Opening is { Available: false });
        await group.Opening!.DisposeAsync();
        using var late = new P2pAuthenticatedContext(Stream.Null, key, 8, P2pAuthRole.Client, 2, Sample.OwnerIp, Peer);
        Reject<InvalidOperationException>(() => group.Opening.Attach(late, (_, _, _) => Task.CompletedTask));
    }
}
