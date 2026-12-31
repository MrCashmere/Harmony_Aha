using System.IO.Compression;
using System.Net.Sockets;
using System.Text.Json.Nodes;

internal static class AuthenticationTests
{
    private static async Task<Observer> Authenticate(SyntheticPeer phone)
    {
        using var radio = phone.Attach();
        var log = new Observer();
        int continuations = 0;
        await new PairedProtocol().VerifyAsync(radio, phone.Client, (session, token) =>
        {
            That(phone.Confirmed && session.PeerUuid == phone.Own.SoftBusUuid && session.PeerNetworkId.Length == 64);
            That(log.Events.Last().Auth?.Step == AuthStep.Verified);
            var own = SyntheticPeer.Read(session.OwnNodeInfo.ToArray());
            That(own.GetProperty("FEATURE").GetInt32() == ((1 << 5) | (1 << 1)) && !own.TryGetProperty("ACCOUNT_ID", out _));
            continuations++;
            return Task.CompletedTask;
        }, default, log, new(GroupTests.Local.ToUpperInvariant(), EndpointReuse: true));
        That(continuations == 1 && phone.Confirmed && radio.Pending == 0 && radio.Written.Count == 5);
        return log;
    }

    private static async Task<ShareException> Refused(SyntheticPeer phone, Fault expected, int? writes = null)
    {
        using var radio = phone.Attach();
        var log = new Observer();
        bool continued = false;
        var e = await RejectAsync<ShareException>(() => new PairedProtocol().VerifyAsync(radio, phone.Client,
            (_, _) => { continued = true; return Task.CompletedTask; }, default, log));
        That(e.Fault == expected && !phone.Confirmed && !continued && radio.Pending == 0);
        That(!log.Events.Any(p => p.Auth?.Step == AuthStep.Verified) && (writes == null || radio.Written.Count == writes));
        return e;
    }

    internal static void Add()
    {
        Case("Auth / BR ledger publishes GC support before group join without advertising a live group", async () =>
        {
            using var phone = new SyntheticPeer().Modern();
            await Authenticate(phone);
            var node = phone.ClientNode;
            foreach (string field in new[] { "CONN_CAP", "NEW_CONN_CAP", "STATIC_NET_CAP" })
                That(node.GetProperty(field).GetInt32() == ((1 << 1) | (1 << 3)));
            That(node.GetProperty("TRANSPORT_PROTOCOL").GetInt32() == 5);
            That(node.GetProperty("P2P_ROLE").GetInt32() == 0 && node.GetProperty("P2P_MAC_ADDR").GetString() == GroupTests.Local);
            That(!node.TryGetProperty("AUTH_PORT", out _) && !node.TryGetProperty("SESSION_PORT", out _));
        });
        Case("Auth / a client address requires a sharing continuation and a valid prepared interface", async () =>
        {
            using var phone = new SyntheticPeer();
            using var radio = phone.Attach();
            foreach (string bad in new[] { "", "03:00:00:00:00:01", "00:00:00:00:00:00", "abc", GroupTests.Local })
            {
                var error = await RejectAsync<ShareException>(() => new PairedProtocol().VerifyAsync(radio, phone.Client,
                    bad == GroupTests.Local ? null : (_, _) => Task.CompletedTask, default, client: new(bad, EndpointReuse: false)));
                That(error.Fault == Fault.WifiIdentity && radio.Written.Count == 0);
            }
        });
        Case("Auth / BR start advertises an available P2P lane without promising a cached direct endpoint", async () =>
        {
            using var phone = new SyntheticPeer().Modern();
            using var radio = phone.Attach();
            var prepared = new ClientAdvertisement(GroupTests.Local, EndpointReuse: false);
            await new PairedProtocol().VerifyAsync(radio, phone.Client, (_, _) => Task.CompletedTask, default, client: prepared);
            var node = phone.ClientNode;
            That(node.GetProperty("FEATURE").GetInt32() == 1 << 5);
            That(node.GetProperty("TRANSPORT_PROTOCOL").GetInt32() == 5 && node.GetProperty("P2P_ROLE").GetInt32() == 0);
            foreach (var field in new[] { "CONN_CAP", "NEW_CONN_CAP", "STATIC_NET_CAP" })
                That(node.GetProperty(field).GetInt32() == ((1 << 1) | (1 << 3)));
            That(!node.TryGetProperty("AUTH_PORT", out _) && !node.TryGetProperty("SESSION_PORT", out _));
            That(!prepared.ToString().Contains(GroupTests.Local));
        });
        Case("Auth / pair-only verification leaves P2P unadvertised", async () =>
        {
            using var phone = new SyntheticPeer().Modern();
            using var radio = phone.Attach();
            await new PairedProtocol().VerifyAsync(radio, phone.Client, null, default);
            var node = phone.ClientNode;
            foreach (string field in new[] { "CONN_CAP", "NEW_CONN_CAP", "STATIC_NET_CAP" })
                That(node.GetProperty(field).GetInt32() == (1 << 1));
            That(node.GetProperty("FEATURE").GetInt32() == (1 << 5) && node.GetProperty("TRANSPORT_PROTOCOL").GetInt32() == 1);
            That(!node.TryGetProperty("P2P_ROLE", out _) && !node.TryGetProperty("P2P_MAC_ADDR", out _));
        });
        Test("Auth / legacy callers do not advertise compression without an explicit opt-in", () =>
        {
            LocalIdentity id = Fixture.Identity();
            var hello = SyntheticPeer.Read(AuthConversation.CreateIdentityPayload(id.DeviceId, id.SoftBusUuid));
            That(hello.GetProperty("supportInfoCompress").GetString() == "false");
            var node = SyntheticPeer.Read(BrNodeInfoCodec.CreateOwnNodeInfo(id.DeviceId).Payload);
            That(node.GetProperty("FEATURE").GetInt32() == 0);
        });
        Case("Auth / unsupported local runtime is not reported as a phone request", async () =>
        {
            using var phone = new SyntheticPeer();
            using var radio = new TestRadio { Sent = _ => throw new PlatformNotSupportedException() };
            var error = await RejectAsync<ShareException>(() => new PairedProtocol().VerifyAsync(radio, phone.Client, null, default));
            That(error.Fault == Fault.AuthRuntime && error.PeerCode == null);
        });
        Case("Auth / non-negotiated compressed node stops without acknowledging it", async () =>
        {
            using var phone = new SyntheticPeer().Modern(false);
            using var radio = new TestRadio();
            radio.Sent = frame =>
            {
                foreach (var outer in phone.Reply(frame))
                {
                    var inner = SoftBusFrames.DecodeAuthentication(outer.Payload);
                    var reply = inner.DataType == AuthConversation.DeviceInfoDataType
                        ? phone.ServerFrame(inner.DataType, inner.Module, inner.Payload, flag: 1)
                        : outer;
                    That(radio.Incoming.Writer.TryWrite(reply));
                }
            };
            var e = await RejectAsync<ShareException>(() => new PairedProtocol().VerifyAsync(radio, phone.Client, null, default));
            That(e.Fault == Fault.NodeCompression && !phone.Confirmed && radio.Written.Count == 4);
        });
        Case("Auth / v2 and v3 optional outbound attestation, ordinary paired peer acknowledgement", async () =>
        {
            foreach (int version in new[] { 2, 3 })
            {
                using var phone = new SyntheticPeer().Modern(false);
                phone.Version = version;
                phone.SoftBusVersion = version == 2 ? 100 : 101;
                var log = await Authenticate(phone);
                That(!phone.ReceivedCompressed && !phone.SentCompressed);
                var details = log.Events.Select(x => x.Auth!.Value).ToArray();
                That(details.Select(x => x.Step).Distinct().SequenceEqual(Enum.GetValues<AuthStep>()));
                That(details.All(x => x.Link == AuthLink.Bluetooth));
                That(details.Last().PeerVersion == version && details.Last().CertificateRequested == true);
            }
        });
        Case("Auth / two-way gzip negotiation, compressed early NodeInfo and plain response", async () =>
        {
            foreach (bool plain in new[] { false, true })
            {
                using var phone = new SyntheticPeer().Modern();
                phone.EarlyNode = true;
                phone.PlainResponse = plain;
                var log = await Authenticate(phone);
                That(phone.SawCompression && phone.ReceivedCompressed && phone.SentCompressed == !plain);
                That(log.Events.Last().Auth!.Value.NodeCompressed == !plain);
            }
        });
        Case("Auth / legacy peer without optional flags keeps a plain connection", async () =>
        {
            using var phone = new SyntheticPeer();
            phone.ChangeHello = o =>
            {
                foreach (var key in new[] { "authVersion", "USERID", "supportInfoCompress", "IS_NEED_PACK_CERT", "softbusVersion" })
                    o.Remove(key);
            };
            phone.ChangeNode = o => { o.Remove("USERID"); o.Remove("authVersion"); };
            await Authenticate(phone);
            That(!phone.SentCompressed && !phone.ReceivedCompressed);
        });
        Case("Auth / actual phone refusal preserves error 16387 without retry or continuation", async () =>
        {
            using var phone = new SyntheticPeer().Modern();
            phone.RejectProof = true;
            var error = await Refused(phone, Fault.PeerRejected, 2);
            That(error.PeerCode == 16387);
            var top = Reject<ShareException>(() => PeerAuthentication.CheckRejection(JsonSerializer.Deserialize<JsonElement>("{\"errorCode\":-37}")));
            That(top.Fault == Fault.PeerRejected && top.PeerCode == -37);
        });
        Case("Auth / unsupported authentication versions and ambiguous certificate requests stop before proof", async () =>
        {
            foreach (int version in new[] { -1, 4, 99 })
            {
                using var phone = new SyntheticPeer().Modern();
                phone.Version = version;
                await Refused(phone, Fault.PeerAuthVersion, 1);
            }
            foreach (var key in new[] { "UDID_SHORT_HASH", "accountHash", "softbusVersion" })
            {
                using var phone = new SyntheticPeer().Modern();
                phone.ChangeHello = o => o.Remove(key);
                await Refused(phone, Fault.Certificate, 1);
            }
            using var unknown = new SyntheticPeer().Modern();
            unknown.SoftBusVersion = 123;
            await Refused(unknown, Fault.Certificate, 1);
        });
        Case("Auth / unsolicited certificate material never establishes identity", async () =>
        {
            using var phone = new SyntheticPeer().Modern();
            phone.IncludeChain = true;
            await Refused(phone, Fault.Certificate, 4);
            using var header = new SyntheticPeer().Modern();
            header.ChangeHello = o => o["ROOT_CERTS"] = "not-supported";
            await Refused(header, Fault.Certificate, 1);
        });
        Case("Auth / committed account, device, version, user and network checked on encrypted node", async () =>
        {
            Action<JsonObject>[] changes =
            [
                o => o["DEVICE_UDID"] = new string('B', 64), o => o["USERID"] = 200,
                o => o["ACCOUNT_ID"] = 77, o => o["authVersion"] = 2,
                o => o.Remove("authVersion"), o => o.Remove("NETWORK_ID"), o => o["CODE"] = 7
            ];
            foreach (var change in changes)
            {
                using var phone = new SyntheticPeer().Modern();
                phone.ChangeNode = change;
                await Refused(phone, Fault.NodeValidation, 4);
            }
            using var mismatched = new SyntheticPeer().Modern();
            mismatched.ChangeHello = o => o["UDID_SHORT_HASH"] = new string('0', 16);
            await Refused(mismatched, Fault.NodeValidation, 4);
        });
        Case("Auth / authenticated gzip required before decompression or node acknowledgement", async () =>
        {
            using var phone = new SyntheticPeer().Modern();
            phone.BadTag = true;
            phone.EncodeNode = _ => [1, 2, 3];
            await Refused(phone, Fault.Authentication, 4);
        });
        Case("Auth / malformed, truncated and over-limit gzip data never reaches the ledger", async () =>
        {
            Func<byte[], byte[]>[] transforms =
            [
                _ => [1, 2, 3], bytes => bytes[..^4],
                bytes => { bytes[^8] ^= 1; return bytes; },
                _ =>
                {
                    using var output = new MemoryStream();
                    using (var gzip = new GZipStream(output, CompressionLevel.Fastest, true))
                        gzip.Write(new byte[SoftBusSessionCipher.MaximumPlaintextLength + 1]);
                    return output.ToArray();
                }
            ];
            foreach (var transform in transforms)
            {
                using var phone = new SyntheticPeer().Modern();
                phone.EncodeNode = transform;
                await Refused(phone, Fault.NodeCompression, 4);
            }
        });
        Case("Auth / missing peer close acknowledgement cannot become a verified session", async () =>
        {
            using var phone = new SyntheticPeer().Modern();
            phone.SuppressClose = true;
            using var radio = phone.Attach();
            var respond = radio.Sent!;
            radio.Sent = frame =>
            {
                respond(frame);
                if (phone.Confirmed)
                    radio.Incoming.Writer.TryComplete();
            };
            var log = new Observer();
            await RejectAsync<EndOfStreamException>(() => new PairedProtocol().VerifyAsync(radio, phone.Client,
                (_, _) => throw new Exception("Unexpected continuation"), default, log));
            That(phone.Confirmed && radio.Pending == 0 && log.Events.Last().Auth?.Step == AuthStep.CloseAck);
        });
        Case("Auth / duplicate identity field and invalid compression marker stop negotiation", async () =>
        {
            using var phone = new SyntheticPeer().Modern();
            phone.ChangeHello = o => o["supportInfoCompress"] = "optional";
            await Refused(phone, Fault.NodeCompression, 1);
            using var duplicate = new SyntheticPeer().Modern();
            using var radio = new TestRadio();
            radio.Sent = frame =>
            {
                var hello = duplicate.Reply(frame).Single();
                var inner = SoftBusFrames.DecodeAuthentication(hello.Payload);
                string json = Encoding.UTF8.GetString(inner.Payload).Replace("{", "{\"authVersion\":0,");
                That(radio.Incoming.Writer.TryWrite(duplicate.ServerFrame(inner.DataType, inner.Module, Encoding.UTF8.GetBytes(json))));
            };
            var e = await RejectAsync<ShareException>(() => new PairedProtocol().VerifyAsync(radio, duplicate.Client, null, default));
            That(e.Fault == Fault.Authentication && radio.Written.Count == 1);
        });
        Case("Auth / certificate request and gzip accepted on a loopback P2P session only after bound proof", async () =>
        {
            using var peer = new SyntheticPeer().Modern();
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start(1);
            using var time = new CancellationTokenSource(TimeSpan.FromSeconds(7));
            using var mac = new TcpClient(AddressFamily.InterNetwork);
            await mac.ConnectAsync((IPEndPoint)listener.LocalEndpoint, time.Token);
            using var phone = await listener.AcceptTcpClientAsync(time.Token);
            var responder = peer.CompleteAsync(phone.GetStream(), time.Token);
            var log = new List<AuthDetails>();
            var local = BrNodeInfoCodec.CreateOwnNodeInfo(peer.Client.Identity.DeviceId, supportInfoCompression: true);
            var res = await P2pTcpAuthenticationClient.RunAsync(mac.GetStream(), peer.Client.Identity, peer.Client.Binding,
                peer.Own.SoftBusUuid, local.Payload, GroupTests.Client, GroupTests.Sample.OwnerIp, GroupTests.Local,
                GroupTests.Peer, time.Token, continuation: null, observed: log.Add);
            await responder;
            That(res.Authenticated && res.LinkHandshakeWritten && peer.SentCompressed && peer.ReceivedCompressed);
            That(log.Last() is { Link: AuthLink.WiFi, Step: AuthStep.Verified, PeerVersion: 3, CertificateRequested: true, NodeCompressed: true });
        });
        Test("Auth / Wi-Fi identity must match the previously authenticated Bluetooth peer", () =>
        {
            using var phone = new SyntheticPeer().Modern();
            var exchange = new PeerAuthentication(AuthLink.WiFi, null);
            var hello = JsonSerializer.SerializeToElement(new
            {
                TECmd = "retAuthInfo", TEData = phone.Own.SoftBusUuid, TEDeviceId = phone.Own.DeviceId
            });
            var error = Reject<ShareException>(() => exchange.AcceptIdentity(hello, phone.Own.DeviceId, new string('0', 64)));
            That(error.Fault == Fault.PeerIdentity && exchange.Step == AuthStep.Identity);
        });
    }
}
