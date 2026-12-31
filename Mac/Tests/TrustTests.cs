using System.IO.Compression;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using HwCommShare.Independent.Protocol;
using Org.BouncyCastle.Math.EC.Rfc8032;

internal sealed class SyntheticPeer : IDisposable
{
    // Independent ephemeral participants for functional interoperability tests.
    internal readonly PairProfile Client;
    internal readonly LocalIdentity Own = Fixture.Identity();
    private readonly byte[] seed = RandomNumberGenerator.GetBytes(32);
    private readonly HiChainPskEcV1Server server;
    private int step;
    private long outgoing = 1;
    internal long Sequence;
    internal byte[] Key = [];
    internal bool Confirmed;
    internal JsonElement LinkHandshake, ClientNode;
    internal bool ChangeIdentity;
    internal bool RequestCertificate;
    internal int Version, SoftBusVersion = 100;
    internal bool Compression, SuppressClose, EarlyNode, RejectProof, IncludeChain, BadTag, PlainResponse;
    internal bool SawCompression, SentCompressed, ReceivedCompressed;
    internal Action<JsonObject>? ChangeHello, ChangeNode;
    internal Func<byte[], byte[]>? EncodeNode;
    private const long Account = 2026000000000123456L;
    private static string Digest(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static byte[] Pack(JsonObject body) => Encoding.UTF8.GetBytes(body.ToJsonString() + "\0");
    internal SyntheticPeer Modern(bool compressed = true)
    {
        Version = 3;
        RequestCertificate = true;
        Compression = compressed;
        return this;
    }
    internal SyntheticPeer(SyntheticPeer partner) : this(partner.Client, partner.Own, partner.seed) { }
    internal SyntheticPeer(PairProfile client, LocalIdentity own, byte[] serverSeed)
    {
        Own = own;
        Client = client;
        seed = serverSeed.ToArray();
        var binding = Client.Binding;
        server = new(seed, binding.OwnPublicKey, binding.PeerAuthId, Encoding.UTF8.GetBytes(Client.Identity.DeviceId), binding.GroupId);
    }
    internal SyntheticPeer()
    {
        LocalIdentity id = Fixture.Identity();
        byte[] clientSeed = RandomNumberGenerator.GetBytes(32), local = new byte[32], remote = new byte[32];
        Ed25519.GeneratePublicKey(clientSeed, 0, local, 0);
        Ed25519.GeneratePublicKey(seed, 0, remote, 0);
        var binding = new IndependentBinding(1, IndependentBindingStore.EcSpekeProtocol, "synthetic", "test", "owner", id.DeviceId,
            clientSeed, local, Encoding.UTF8.GetBytes(Own.DeviceId), remote, 0, Own.DeviceId, DateTimeOffset.UtcNow);
        Client = new(Fixture.Phone, id, binding);
        server = new(seed, local, binding.PeerAuthId, Encoding.UTF8.GetBytes(id.DeviceId), binding.GroupId);
    }
    internal static JsonElement Read(byte[] bytes) => JsonSerializer.Deserialize<JsonElement>(bytes.AsSpan(0, bytes.Length - (bytes[^1] == 0 ? 1 : 0)));
    internal ConnectionFrame ServerFrame(uint type, int module, byte[] bytes, long? sequence = null, int flag = 0)
    {
        var outer = new ConnectionFrame(14, outgoing, 3, SoftBusFrames.EncodeAuthentication(new(type, module, sequence ?? Sequence, flag, bytes)));
        outgoing += 2;
        return outer;
    }
    internal ConnectionFrame[] Reply(ConnectionFrame incoming)
    {
        That(incoming.Module == 14);
        var frame = SoftBusFrames.DecodeAuthentication(incoming.Payload);
        if (step == 0)
            Sequence = frame.Sequence;
        That(Sequence == frame.Sequence);
        switch (step++)
        {
            case 0:
                That(frame.DataType == AuthConversation.DeviceIdentityDataType);
                var identity = Read(frame.Payload);
                That(identity.GetProperty("TEDeviceId").GetString() == Client.Identity.DeviceId);
                SawCompression = identity.GetProperty("supportInfoCompress").GetString() == "true";
                That(!identity.TryGetProperty("IS_NEED_PACK_CERT", out _));
                var hello = new JsonObject
                {
                    ["TECmd"] = "retAuthInfo",
                    ["TEData"] = Own.SoftBusUuid,
                    ["TEDeviceId"] = ChangeIdentity ? new string('0', 64) : Own.DeviceId,
                    ["softbusVersion"] = SoftBusVersion,
                    ["authVersion"] = Version,
                    ["IS_NEED_PACK_CERT"] = RequestCertificate,
                    ["supportInfoCompress"] = Compression ? "true" : "false",
                    ["USERID"] = 100
                };
                if (Version >= 2)
                {
                    hello["UDID_SHORT_HASH"] = Digest(Own.DeviceId)[..16];
                    hello["accountHash"] = Digest(Account.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
                ChangeHello?.Invoke(hello);
                var name = Pack(hello);
                return [ServerFrame(AuthConversation.DeviceIdentityDataType, 1, name)];
            case 1:
                That(frame.DataType == AuthConversation.HiChainDataType);
                if (RejectProof)
                    return [ServerFrame(AuthConversation.HiChainDataType, 3, "{\"payload\":{\"errorCode\":16387}}"u8.ToArray())];
                return [ServerFrame(AuthConversation.HiChainDataType, 3, server.ProcessClientRequest(Read(frame.Payload)))];
            case 2:
                var result = server.ProcessClientConfirm(Read(frame.Payload));
                Key = result.SessionKey;
                var node = new JsonObject
                {
                    ["CODE"] = 5, ["DEVICE_UDID"] = Own.DeviceId,
                    ["NETWORK_ID"] = Digest(Own.SoftBusUuid), ["authVersion"] = Version,
                    ["USERID"] = 100, ["ACCOUNT_ID"] = Account
                };
                if (IncludeChain)
                    node["ATTEST_CERTS"] = "unsupported";
                ChangeNode?.Invoke(node);
                byte[] body = Pack(node);
                SentCompressed = SawCompression && Compression && !PlainResponse;
                if (SentCompressed)
                {
                    using var compressed = new MemoryStream();
                    using (var gzip = new GZipStream(compressed, CompressionLevel.Fastest, true))
                        gzip.Write(body);
                    body = compressed.ToArray();
                }
                if (EncodeNode != null)
                    body = EncodeNode(body);
                var envelope = SoftBusSessionCipher.Encrypt(Key, Sequence, body);
                if (BadTag)
                    envelope[^1] ^= 1;
                var confirm = ServerFrame(AuthConversation.HiChainDataType, 3, result.Confirm);
                var info = ServerFrame(AuthConversation.DeviceInfoDataType, 5, envelope, flag: SentCompressed ? 1 : 0);
                return EarlyNode ? [info, confirm] : [confirm, info];
            case 3:
                That(frame.DataType == AuthConversation.DeviceInfoDataType);
                ReceivedCompressed = frame.Flag == 1;
                That(ReceivedCompressed == (SawCompression && Compression));
                var peer = SoftBusSessionCipher.Decrypt(Key, Sequence, frame.Payload);
                if (ReceivedCompressed)
                {
                    using var stream = new MemoryStream(peer);
                    using var gzip = new GZipStream(stream, CompressionMode.Decompress);
                    using var raw = new MemoryStream();
                    gzip.CopyTo(raw);
                    peer = raw.ToArray();
                }
                That(BrNodeInfoCodec.ValidatePeerNodeInfo(peer, Client.Identity.DeviceId).DeviceIdMatches);
                var local = ClientNode = Read(peer);
                That(!local.EnumerateObject().Any(p => p.Name.EndsWith("_CERTS", StringComparison.Ordinal)));
                if (SuppressClose)
                    return [];
                return [ServerFrame(AuthConversation.CloseAckDataType, 0, [0])];
            case 4:
                That(frame.DataType == AuthConversation.CloseAckDataType);
                Confirmed = true;
                return [];
            default:
                throw new InvalidOperationException("Unexpected synthetic frame.");
        }
    }
    internal TestRadio Attach()
    {
        var r = new TestRadio();
        r.Sent = frame => { foreach (var item in Reply(frame)) That(r.Incoming.Writer.TryWrite(item)); };
        return r;
    }
    internal async Task CompleteAsync(NetworkStream stream, CancellationToken token, Func<Task>? beforeCloseAck = null)
    {
        while (!Confirmed)
        {
            var item = await P2pTcpAuthenticationServer.ReadAsync(stream, token);
            foreach (var reply in Reply(item))
            {
                if (beforeCloseAck != null && SoftBusFrames.DecodeAuthentication(reply.Payload).DataType == AuthConversation.CloseAckDataType)
                    await beforeCloseAck();
                await P2pTcpAuthenticationServer.WriteAsync(stream, reply, token);
            }
        }
        var request = await P2pTcpAuthenticationServer.ReadAsync(stream, token);
        var payload = SoftBusFrames.DecodeAuthentication(request.Payload);
        That(payload.DataType == WifiDirectNegotiation.ConnectionDataType && payload.Module == 15);
        var root = Read(SoftBusSessionCipher.Decrypt(Key, Sequence, payload.Payload));
        That(root.GetProperty("KEY_COMMAND_TYPE").GetInt32() == 13);
        LinkHandshake = root;
    }
    public void Dispose()
    {
        Client.Dispose();
        server.Dispose();
        CryptographicOperations.ZeroMemory(Key);
        CryptographicOperations.ZeroMemory(seed);
    }
}

internal sealed class ScriptRadio : IRadio
{
    internal readonly List<TestRadio> Open = [];
    public Task<IReadOnlyList<Phone>> DiscoverAsync(DiscoveryMode mode, Action<Phone> found, CancellationToken token)
    {
        found(Fixture.Phone);
        return Task.FromResult<IReadOnlyList<Phone>>([Fixture.Phone]);
    }
    public Task<IRfcommTransport> ConnectAsync(Phone phone, CancellationToken token, IFeedback? feedback = null)
    {
        var transport = new TestRadio();
        Open.Add(transport);
        return Task.FromResult<IRfcommTransport>(transport);
    }
}
internal sealed class ScriptPair(bool failVerify, MemoryVault vault) : ITrustProtocol
{
    internal byte[]? Candidate;
    public Task<IndependentBinding> PairAsync(IRfcommTransport transport, LocalIdentity identity, IFeedback ui, CancellationToken token)
    {
        using var p = Fixture.Pair();
        Candidate = p.Binding.OwnEd25519Seed.ToArray();
        return Task.FromResult(p.Binding with
        {
            OwnDeviceId = identity.DeviceId,
            OwnEd25519Seed = Candidate
        });
    }
    public Task VerifyAsync(IRfcommTransport transport, PairProfile profile, Func<AuthenticatedSessionContext, CancellationToken, Task>? next, CancellationToken token, IFeedback? feedback = null, ClientAdvertisement? client = null)
    {
        That(next == null && client == null && !vault.Data.ContainsKey(Slot.Profile));
        if (failVerify)
            throw new ShareException(Fault.Authentication);
        return Task.CompletedTask;
    }
}

internal static class TrustTests
{
    internal static void Add()
    {
        Case("Trust / independent paired BR proof, verified node, close acknowledgement and lifetime", async () =>
        {
            using var peer = new SyntheticPeer();
            using var radio = peer.Attach();
            var trust = new PairedProtocol();
            AuthenticatedSessionContext? received = null;
            await trust.VerifyAsync(radio, peer.Client, (context, token) =>
            {
                That(context.PeerUuid == peer.Own.SoftBusUuid && peer.Confirmed && peer.Key.SequenceEqual(context.Key.ToArray()));
                That(context.PeerNetworkId.Length == 64 && context.OwnNodeInfo.Length > 0);
                received = context;
                return Task.CompletedTask;
            }, default);
            That(received != null && received.Key.ToArray().All(x => x == 0) && received.OwnNodeInfo.ToArray().All(x => x == 0));
        });
        Case("Trust / peer identity mismatch ends before continuation", async () =>
        {
            using var peer = new SyntheticPeer { ChangeIdentity = true };
            using var radio = peer.Attach();
            var e = await RejectAsync<ShareException>(() => new PairedProtocol().VerifyAsync(radio, peer.Client, (_, _) => throw new Exception(), default));
            That(e.Fault == Fault.PeerIdentity && !peer.Confirmed && radio.Written.Count == 1);
        });
        Case("Trust / additional certificate requirement fails explicitly", async () =>
        {
            using var peer = new SyntheticPeer { RequestCertificate = true };
            using var radio = peer.Attach();
            var e = await RejectAsync<ShareException>(() => new PairedProtocol().VerifyAsync(radio, peer.Client, (_, _) => throw new Exception(), default));
            That(e.Fault == Fault.Certificate && !peer.Confirmed && radio.Written.Count == 1);
        });
        Case("Trust / fresh transport required before saving, erase a failed candidate", async () =>
        {
            foreach (var fail in new[] { true, false })
            {
                var vault = new MemoryVault();
                var radio = new ScriptRadio();
                var pair = new ScriptPair(fail, vault);
                var client = new MobileClient(new(vault), radio, pair, new TestStation(), new(new SyntheticInternet()), 501, 0);
                var work = client.PairAsync(Fixture.Phone, new Observer(), default);
                if (fail)
                    await RejectAsync<ShareException>(() => work);
                else
                    await work;
                That(vault.Data.ContainsKey(Slot.Profile) == !fail && radio.Open.Count == 2 && radio.Open.All(x => x.Disposed));
                That(pair.Candidate!.All(x => x == 0));
                if (!fail)
                {
                    client.SetAutomatic(true);
                    That(client.Saved()!.Automatic);
                    client.Forget();
                    That(client.Saved() == null);
                }
            }
        });
        Case("Trust / fresh P2P paired proof and encrypted link handshake over loopback TCP", async () =>
        {
            using var peer = new SyntheticPeer();
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start(1);
            using var time = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            using var station = new TcpClient(AddressFamily.InterNetwork);
            await station.ConnectAsync((IPEndPoint)listener.LocalEndpoint, time.Token);
            using var phone = await listener.AcceptTcpClientAsync(time.Token);
            var responder = peer.CompleteAsync(phone.GetStream(), time.Token);
            byte[] node = BrNodeInfoCodec.CreateOwnNodeInfo(peer.Client.Identity.DeviceId).Payload;
            bool reached = false;
            var res = await P2pTcpAuthenticationClient.RunAsync(station.GetStream(), peer.Client.Identity, peer.Client.Binding, peer.Own.SoftBusUuid,
                node, GroupTests.Client, GroupTests.Sample.OwnerIp, GroupTests.Local, GroupTests.Peer, time.Token, (ctx, _) =>
                {
                    That(ctx.LocalRole == P2pAuthRole.Client && ctx.Key.ToArray().SequenceEqual(peer.Key));
                    reached = true;
                    return Task.FromResult<object>(true);
                });
            await responder;
            That(reached && res.Authenticated && res.LinkHandshakeWritten);
        });
    }
}
