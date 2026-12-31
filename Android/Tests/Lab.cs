using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HwCommShare.Independent;

internal static partial class Lab
{
    private static readonly string Local = new('A', 64), Phone = new('B', 64), Ledger = new('c', 64);
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);
    private static readonly IPAddress GoAddress = IPAddress.Parse("192.168.49.1");
    private static readonly IPAddress Peer = IPAddress.Parse("192.168.49.21");
    private static readonly GoLink Link = new("p2p-wlan0-0", 8, GoAddress, 24, "82:10:22:33:44:55",
        "DIRECT-J3-Tests", "synthetic-group", 2437, () => true);

    internal static async Task RunAsync()
    {
        CapabilityNegotiation.SelfTest();
        CheckLink();
        TestModem();
        await TestProfileAsync();
        await TestStreamAsync();
        await TestNegotiationAsync(false);
        await TestNegotiationAsync(true);
        Console.WriteLine("PASS · BR dispatch, query/join, encrypted disconnect and rejection");
    }

    private static void Check(bool ok, string? label = null)
    {
        if (!ok) throw new Exception(label ?? "validation failed");
    }

    private static void Expect<T>(Action action) where T : Exception
    {
        try { action(); } catch (T) { return; }
        throw new Exception("expected " + typeof(T).Name);
    }

    private static async Task ExpectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); } catch (T) { return; }
        throw new Exception("expected " + typeof(T).Name);
    }

    private static void CheckLink()
    {
        Check(Link.IsPeer(Peer));
        foreach (string ip in new[] { "192.168.49.1", "192.168.49.0", "192.168.49.255", "192.168.1.2", "::1", "127.0.0.1" })
            Check(!Link.IsPeer(IPAddress.Parse(ip)));
        foreach (string addr in new[] { "00:00:00:00:00:00", "02:00:00:00:00:00", "03:00:00:00:00:05", "ab:cd" })
            Check(!GoLink.IsMac(addr));
        Check(GoLink.IsDeviceAddress("03:01:02:03:04:05"));
        foreach (string value in new[] { "x y", "wlan0\n", "p2p0/1", "p2p;$", "-c", ".." })
            Check(!GoLink.IsInterface(value));
        Check(new MobilePath(Link, Peer, "1.1.1.1 1.1.1.1 8.8.8.8").Dns.Count == 2);
        foreach (string server in new[] { "127.1", "127.0.0.1", "0.0.0.0", "192.0.2.2", "192.168.49.3", "::1", "224.0.0.1", "169.254.8.3", "" })
            Expect<ShareError>(() => new MobilePath(Link, Peer, server));
        Console.WriteLine("PASS · owned group, peer source and DNS selection");
    }

    private sealed class Vault : IPrivateStore
    {
        private readonly byte[] key = RandomNumberGenerator.GetBytes(32);
        public byte[] Seal(byte[] clear)
        {
            using var aes = new AesGcm(key, 16);
            byte[] output = new byte[28 + clear.Length];
            RandomNumberGenerator.Fill(output.AsSpan(0, 12));
            aes.Encrypt(output.AsSpan(0, 12), clear, output.AsSpan(28), output.AsSpan(12, 16));
            return output;
        }
        public byte[] Open(byte[] data)
        {
            using var aes = new AesGcm(key, 16);
            byte[] output = new byte[data.Length - 28];
            aes.Decrypt(data.AsSpan(0, 12), data.AsSpan(28), data.AsSpan(12, 16), output);
            return output;
        }
    }

    private static async Task TestProfileAsync()
    {
        var temp = Directory.CreateTempSubdirectory("receiver");
        const string Address = "A1:B2:C3:D4:E5:F6";
        var vault = new Vault();
        try
        {
            var profile = new Profile(temp.FullName, Address, vault);
            string directory = Path.Combine(temp.FullName, Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(Address))));
            UserDataProtection.Provider.Value = vault;
            var identity = LocalIdentity.Load(directory, true);
            var keys = new IndependentBindingStore(directory);
            byte[] seed = keys.GetOrCreatePendingSeed(identity.DeviceId);
            keys.Commit(new IndependentBinding(1, IndependentBindingStore.EcSpekeProtocol,
                "test", "lab", "owner", identity.DeviceId, seed, new byte[32],
                Encoding.ASCII.GetBytes(Phone), new byte[32], 0, Phone, DateTimeOffset.UtcNow));
            UserDataProtection.Provider.Value = null;
            Check(profile.Bound && profile.Load().Item1 == identity);
            Check(!new Profile(temp.FullName, "A1:B2:C3:D4:E5:F7", vault).Bound);
            Expect<CryptographicException>(() => new Profile(temp.FullName, Address, new Vault()).Load());
            byte[] file = File.ReadAllBytes(keys.BindingPath);
            Check(!Encoding.UTF8.GetString(file).Contains(identity.DeviceId));
            file[^1] ^= 1;
            File.WriteAllBytes(keys.BindingPath, file);
            Expect<CryptographicException>(() => profile.Load());
            profile.Forget();
            Check(!profile.Bound && !Directory.Exists(directory));
            var ui = new PairingUi(_ => { }, _ => Task.FromResult("012345"u8.ToArray()));
            Check((await ui.ReadOnceAsync(default)).Length == 6);
            await ExpectAsync<InvalidOperationException>(async () => await ui.ReadOnceAsync(default));
            var bad = "111a33"u8.ToArray();
            var invalid = new PairingUi(_ => { }, _ => Task.FromResult(bad));
            await ExpectAsync<InvalidDataException>(async () => await invalid.ReadOnceAsync(default));
            Check(bad.All(b => b == 0));
        }
        finally { UserDataProtection.Provider.Value = null; temp.Delete(true); }
        Console.WriteLine("PASS · local identity, sealed binding, tamper rejection, forget and one-shot PIN");
    }

    private sealed class Fragments(byte[] content) : MemoryStream(content)
    {
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(1, count));
        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(1, buffer.Length)]);
    }

    private static async Task TestStreamAsync()
    {
        byte[] bytes = SoftBusFrames.Encode(new ConnectionFrame(14, 8765, 3, [2, 5, 6]));
        using var dest = new MemoryStream();
        using var transport = new StreamRfcomm(new Fragments(bytes), dest, () => { });
        var frame = await transport.ReadFrameAsync(Limit);
        await transport.WriteFrameAsync(frame, Limit);
        Check(bytes.SequenceEqual(dest.ToArray()) && transport.GetWriteStatistics().CompletedFrames == 1);
        foreach (byte[] invalid in new[] { bytes[..10], bytes[..^1], new byte[24], bytes[..24] })
        {
            int closes = 0;
            if (invalid.Length == 24) BinaryPrimitives.WriteUInt32LittleEndian(invalid.AsSpan(20), uint.MaxValue);
            using var source = new StreamRfcomm(new Fragments(invalid), Stream.Null, () => closes++);
            try { await source.ReadFrameAsync(Limit); throw new Exception("accepted invalid frame"); }
            catch (Exception e) when (e is InvalidDataException or EndOfStreamException) { }
            Check(closes == 1);
        }

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint);
        using var phone = await listener.AcceptTcpClientAsync();
        using var live = new StreamRfcomm(client.GetStream(), client.GetStream(), client.Dispose);
        using var safety = new CancellationTokenSource(Limit);
        var read = live.ReadSessionFrameAsync(TimeSpan.FromMilliseconds(250), safety.Token);
        await ExpectAsync<InvalidOperationException>(() => live.ReadFrameAsync(Limit));
        await Task.Delay(350);
        Check(!read.IsCompleted, "idle BR link timed out");
        await phone.GetStream().WriteAsync(bytes.AsMemory(0, 1));
        await ExpectAsync<TimeoutException>(() => read.WaitAsync(safety.Token));
        Console.WriteLine("PASS · fragmented RFCOMM, length cap, single reader, idle and partial-frame timeout");
    }

    private static async Task TestNegotiationAsync(bool refuse)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint);
        using var phone = await listener.AcceptTcpClientAsync();
        using var mobile = new StreamRfcomm(phone.GetStream(), phone.GetStream(), phone.Dispose);
        using var radio = new StreamRfcomm(client.GetStream(), client.GetStream(), client.Dispose);
        using var inbox = new BrSessionInbox(radio);
        const int keyId = 462;
        byte[] key = RandomNumberGenerator.GetBytes(32);
        var auth = new AuthenticatedSessionContext(radio, new LocalIdentity(Local, Ledger), Phone, new string('e', 64),
            new string('f', 64), keyId, key, BrNodeInfoCodec.CreateOwnNodeInfo(Local).Payload, new BrControl(), null);
        var go = new GoNegotiation(auth, inbox, Link);
        using var limit = new CancellationTokenSource(Limit);
        CancellationToken ct = limit.Token;
        Task reader = go.ReceiveAsync(ct);
        async Task<JsonElement> Receive()
        {
            var frame = SoftBusFrames.DecodeAuthentication((await mobile.ReadFrameAsync(Limit, ct)).Payload);
            Check(frame.Module == 15 && frame.DataType == WifiDirectNegotiation.ConnectionDataType);
            return JsonSerializer.Deserialize<JsonElement>(SoftBusSessionCipher.Decrypt(key, keyId, frame.Payload));
        }
        long sequence = 1;
        Task Reply(object value)
        {
            var envelope = SoftBusSessionCipher.Encrypt(key, keyId, JsonSerializer.SerializeToUtf8Bytes(value));
            return mobile.WriteFrameAsync(new ConnectionFrame(14, sequence += 2, 3,
                SoftBusFrames.EncodeAuthentication(new(0xFFFF0004, 15, 0, 0, envelope))), Limit, ct);
        }
        var invite = go.InviteAsync(30211, ct);
        Check((await Receive()).GetProperty("KEY_COMMAND_TYPE").GetInt32() == 30);
        await mobile.WriteFrameAsync(new ConnectionFrame(11, 1, 3, JsonSerializer.SerializeToUtf8Bytes(
            new { KEY_METHOD = 4, KEY_WINDOWS = 20, KEY_ACK_SEQ_NUM = 5 })), Limit, ct);
        Check((await mobile.ReadFrameAsync(Limit, ct)).Module == 11);
        await mobile.WriteFrameAsync(new ConnectionFrame(13, 3, 3, [48, 1, 2]), Limit, ct);
        Check((await inbox.ReadFrameAsync(Limit, ct)).Module == 13);
        await Reply(new { KEY_COMMAND_TYPE = 31, KEY_MAC = "02:11:33:44:AA:BB", KEY_GC_IP = "" });
        await invite;
        var request = await Receive();
        Check(request.GetProperty("KEY_COMMAND_TYPE").GetInt32() == 8 &&
            request.GetProperty("KEY_GO_PORT").GetInt32() == 30211 &&
            request.GetProperty("KEY_GROUP_CONFIG").GetString() == $"DIRECT-J3-Tests\n{Link.Mac}\nsynthetic-group\n2437\n1");
        Check(request.GetProperty("KEY_GC_MAC").GetString() == "02:11:33:44:aa:bb");
        var join = go.WaitForJoinAsync(ct);
        Check(!join.IsCompleted);
        await Reply(new { KEY_COMMAND_TYPE = 9, KEY_RESULT = refuse ? -4 : 0 });
        if (refuse)
        {
            await ExpectAsync<ShareError>(() => reader);
            Check(!join.IsCompletedSuccessfully);
            limit.Cancel();
            await ExpectAsync<OperationCanceledException>(() => join);
        }
        else
        {
            await join;
            await go.DisconnectAsync();
            Check((await Receive()).GetProperty("KEY_COMMAND_TYPE").GetInt32() == 5);
            limit.Cancel();
            await ExpectAsync<OperationCanceledException>(() => reader);
        }
    }
}
