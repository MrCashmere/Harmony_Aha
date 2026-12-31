using System.Text.Json.Nodes;
using System.Threading.Channels;

internal sealed class Observer : IFeedback
{
    public LinkTrace? Trace { get; init; }
    internal readonly List<ProgressInfo> Events = [];
    internal readonly List<Traffic> Samples = [];
    internal Func<CancellationToken, Task<byte[]>>? Pin
    {
        get; init;
    }
    public void Report(ProgressInfo state)
    {
        lock (Events)
            Events.Add(state);
    }
    public void Traffic(Traffic sample)
    {
        lock (Samples)
            Samples.Add(sample);
    }
    public Task<byte[]> EnterPinAsync(CancellationToken token) => Pin?.Invoke(token) ?? throw new Exception("Unexpected PIN request.");
}

internal sealed class TestRadio : IRfcommTransport
{
    internal readonly Channel<ConnectionFrame> Incoming = Channel.CreateUnbounded<ConnectionFrame>();
    internal readonly List<ConnectionFrame> Written = [];
    internal Action<ConnectionFrame>? Sent;
    internal bool Disposed;
    internal int Pending;
    public ulong? LocalBluetoothAddress { get; init; } = 0x021122334455;
    public async Task<ConnectionFrame> ReadFrameAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (Interlocked.Increment(ref Pending) != 1)
            throw new InvalidOperationException("Simultaneous reads");
        try
        {
            return await Incoming.Reader.ReadAsync(cancellationToken);
        }
        catch (ChannelClosedException) { throw new EndOfStreamException(); }
        finally { Interlocked.Decrement(ref Pending); }
    }
    public Task WriteFrameAsync(ConnectionFrame frame, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Written.Add(frame);
        Sent?.Invoke(frame);
        return Task.CompletedTask;
    }
    public RfcommWriteStatistics GetWriteStatistics() => new(0, 0, 0, 0);
    public void Dispose()
    {
        Disposed = true;
        Incoming.Writer.TryComplete();
    }
}
internal static class GroupTests
{
    internal const string Local = "02:aa:aa:aa:aa:01", Peer = "02:aa:aa:aa:aa:02", Base = "02:aa:aa:aa:aa:03";
    internal static readonly Offer Sample = new("DIRECT-示例", Peer, Base, "sample-only", 5220, IPAddress.Parse("192.168.49.1"), IPAddress.Parse("192.168.49.2"), 32123, true);
    internal static IPAddress Client => Sample.ClientIp!;
    internal static JsonObject Make() => new()
    {
        ["KEY_COMMAND_TYPE"] = 9,
        ["KEY_CONTENT_TYPE"] = 1,
        ["KEY_MAC"] = Peer,
        ["KEY_GO_MAC"] = Peer,
        ["KEY_GC_MAC"] = Local,
        ["KEY_GROUP_CONFIG"] = $"{Sample.Ssid}\n{Base}\n{Sample.Password}\n5220\n1",
        ["KEY_GO_IP"] = Sample.OwnerIp.ToString(),
        ["KEY_GC_IP"] = Client.ToString(),
        ["KEY_GO_PORT"] = Sample.AuthPort
    };
    internal static Offer Parse(JsonObject packet)
    {
        using var json = GroupCodec.Parse(JsonSerializer.SerializeToUtf8Bytes(packet));
        return GroupCodec.ReadOffer(json.RootElement, Peer, Local);
    }

    internal static JsonObject OwnerRequest()
    {
        var request = Make();
        request["KEY_COMMAND_TYPE"] = 8;
        request["KEY_VERSION"] = 2;
        request["KEY_ROLE"] = 2;
        request["KEY_EXPECTED_ROLE"] = 2;
        request["KEY_BRIDGE_SUPPORTED"] = false;
        request["KEY_SELF_WIFI_CONFIG"] = "";
        return request;
    }
    private static (PhoneGroup, TestRadio, List<int>) Setup(Observer observer, Func<int, object?> answer, Action<Action<object>>? receive = null)
    {
        var radio = new TestRadio();
        var key = RandomNumberGenerator.GetBytes(32);
        var br = new AuthenticatedSessionContext(radio, Fixture.Identity(), new('B', 64), new('F', 64), new('C', 64), 8, key, [], new(), null);
        List<int> requests = [];
        int replySequence = 0;
        void Deliver(object value)
        {
            var payload = SoftBusSessionCipher.Encrypt(key, 8, JsonSerializer.SerializeToUtf8Bytes(value));
            radio.Incoming.Writer.TryWrite(new(14, ++replySequence * 2 + 1, 3, SoftBusFrames.EncodeAuthentication(new(
                WifiDirectNegotiation.ConnectionDataType, 15, replySequence, 0, payload))));
        }
        receive?.Invoke(Deliver);
        radio.Sent = frame =>
        {
            if (frame.Module != 14)
                return;
            var inner = SoftBusFrames.DecodeAuthentication(frame.Payload);
            byte[] plain = SoftBusSessionCipher.Decrypt(key, 8, inner.Payload);
            using var doc = GroupCodec.Parse(plain);
            int command = doc.RootElement.GetProperty("KEY_COMMAND_TYPE").GetInt32();
            requests.Add(command);
            object? value = answer(command);
            if (value == null)
                return;
            if (command == 30)
            {
                radio.Incoming.Writer.TryWrite(new(11, 3, 0, "{\"KEY_METHOD\":4,\"KEY_WINDOWS\":4,\"KEY_ACK_SEQ_NUM\":2}"u8.ToArray()));
                radio.Incoming.Writer.TryWrite(new(13, 5, 0, [9, 7]));
            }
            Deliver(value);
        };
        return (new(br, observer), radio, requests);
    }
    private static object Info(string ip = "") => new { KEY_COMMAND_TYPE = 31, KEY_MAC = Peer, KEY_GC_IP = ip };
    internal static void Add()
    {
        Test("Group / station request, four and five field offers, separate BSSID", () =>
        {
            foreach (int frequency in new[] { 0, 2412, 2484, 5220 })
            {
                using var doc = GroupCodec.Parse(GroupCodec.Request(Local, frequency));
                var root = doc.RootElement;
                That(root.GetProperty("KEY_ROLE").GetInt32() == 5 && root.GetProperty("KEY_EXPECTED_ROLE").GetInt32() == 3);
                That(root.GetProperty("KEY_STATION_FREQUENCY").GetInt32() == frequency);
            }
            var o = Make();
            That(Parse(o) == Sample);
            o["KEY_GROUP_CONFIG"] = o["KEY_GROUP_CONFIG"]!.ToString()[..^2];
            That(Parse(o) == Sample with { Dhcp = false } && !Sample.ToString().Contains(Sample.Password));
            Reject<ShareException>(() => GroupCodec.Request("01:00:00:00:00:00", 0));
            Reject<ShareException>(() => GroupCodec.Request(Local, 2413));
        });
        Test("Group / reject mismatched identities, endpoints and unsafe configurations", () =>
        {
            foreach (var (field, value) in new (string, JsonNode)[]{
                ("KEY_GO_MAC",Base),("KEY_GC_MAC",Peer),("KEY_MAC",Local),("KEY_GO_PORT",0),("KEY_GO_PORT",65536),
                ("KEY_GO_IP","127.0.0.1"),("KEY_GO_IP","8.8.8.8"),("KEY_GC_IP","192.168.49.255"),
                ("KEY_GO_IP","192.168.50.1"),("KEY_GO_IP","192.168.49.2"),("KEY_GC_IP","192.168.049.2"),
                ("KEY_GROUP_CONFIG",$"a\n{Base}\nshort\n5220"),("KEY_GROUP_CONFIG",$"a\n{Local}\nexample1\n5220"),
                ("KEY_GROUP_CONFIG",$"a\n{Base}\nexample1\n5555\n5"),("KEY_GROUP_CONFIG",$"a\n{Base}\nexample1\n9999"),
                ("KEY_GROUP_CONFIG",$"{new string('界',11)}\n{Base}\nexample1\n5220"),
                ("KEY_GROUP_CONFIG",$"test\n01:aa:aa:aa:aa:aa\nexample1\n5220")})
            {
                var o = Make();
                o[field] = value;
                That(Reject<ShareException>(() => Parse(o)).Fault == Fault.GroupInvalid);
            }
            Reject<JsonException>(() => GroupCodec.Parse("{\"a\":1,\"a\":1}"u8.ToArray()));
            Reject<ShareException>(() => GroupCodec.Parse(new byte[4097]));
        });
        Case("Group / real encrypted request, BR control and routed inbox, orderly release", async () =>
        {
            var log = new Observer();
            var (group, radio, commands) = Setup(log, c => c switch { 30 => Info(), 8 => Make(), _ => null });
            await group.RunAsync(Local, 5220, async (offer, inbox, ct) =>
            {
                That(offer == Sample && inbox.PostedFrames == 1);
                That((await inbox.ReadFrameAsync(TimeSpan.FromSeconds(1), ct)).Payload[0] == 9);
            }, default);
            That(commands.SequenceEqual(new[] { 30, 8, 5 }) && radio.Pending == 0);
            That(radio.Written.Count(x => x.Module == 11) == 1 && log.Events[^1].Phase == Phase.AskGroup);
        });
        Case("Group / phone closes during admin approval, cancel without writing or misreporting an AP switch", async () =>
        {
            Action<object>? deliver = null;
            var log = new Observer();
            var (group, radio, commands) = Setup(log, c => c switch { 30 => Info(), 8 => Make(), _ => null }, send => deliver = send);
            var wifi = new TestStation { Addresses = [] };
            var vault = new MemoryVault();
            bool dismissed = false;
            wifi.OnAuthorize = async ct =>
            {
                That(log.Events[^1].Phase == Phase.AuthorizeAddress);
                deliver!(new { KEY_COMMAND_TYPE = 5, KEY_MAC = Peer });
                try { await Task.Delay(-1, ct); }
                finally { dismissed = true; }
            };
            var ex = await RejectAsync<ShareException>(() => group.RunAsync(Local, 0, (offer, _, ct) =>
                new StationManager(wifi, new(vault)).UseAsync(wifi.Now, offer, false, log,
                    (_, _) => throw new Exception("Unexpected TCP"), ct), default));
            That(ex.Fault == Fault.GroupClosed && dismissed && radio.Pending == 0);
            That(commands.SequenceEqual(new[] { 30, 8, 5 }) && wifi.Now == TestStation.Previous);
            That(wifi.Activations == 0 && wifi.Actions.SequenceEqual(new[] { "join", "leave", "rejoin" }) && vault.Data.Count == 0);
        });
        Case("Group / ignore disconnects for other peers during address authorization", async () =>
        {
            Action<object>? deliver = null;
            var (group, radio, commands) = Setup(new(), c => c switch { 30 => Info(), 8 => Make(), _ => null }, send => deliver = send);
            await group.RunAsync(Local, 0, async (_, _, ct) =>
            {
                deliver!(new { KEY_COMMAND_TYPE = 5, KEY_MAC = Base });
                await Task.Delay(20, ct);
            }, default);
            That(commands.SequenceEqual(new[] { 30, 8, 5 }) && radio.Pending == 0);
        });
        Case("Group / phone refusal never switches Wi-Fi", async () =>
        {
            var (group, _, commands) = Setup(new(), c => c == 30 ? Info() : new { KEY_COMMAND_TYPE = 9, KEY_RESULT = -42 });
            var ex = await RejectAsync<ShareException>(() => group.RunAsync(Local, 0, (_, _, _) => throw new Exception(), default));
            That(ex.Fault == Fault.GroupRejected && ex.PeerCode == -42 && commands.SequenceEqual(new[] { 30, 8 }));
        });
        Case("Group / existing phone group remains untouched", async () =>
        {
            var (group, _, commands) = Setup(new(), _ => Info("192.168.49.8"));
            var e = await RejectAsync<ShareException>(() => group.RunAsync(Local, 0, (_, _, _) => throw new Exception(), default));
            That(e.Fault == Fault.GroupBusy && commands.SequenceEqual(new[] { 30 }));
        });
        Case("Group / one retry with a bounded query deadline", async () =>
        {
            var (group, radio, commands) = Setup(new(), _ => null);
            var e = await RejectAsync<ShareException>(() => group.RunAsync(Local, 0, (_, _, _) => throw new Exception(), default, 300, 100, 20));
            That(e.Fault == Fault.GroupTimeout && commands.SequenceEqual(new[] { 30, 30 }) && radio.Pending == 0);
        });
        Case("Group / cancel in progress, await cleanup, release exactly once", async () =>
        {
            var (group, radio, commands) = Setup(new(), c => c switch { 30 => Info(), 8 => Make(), _ => null });
            using var stop = new CancellationTokenSource();
            bool released = false;
            await RejectAsync<OperationCanceledException>(() => group.RunAsync(Local, 0, async (_, _, ct) =>
            {
                stop.CancelAfter(15);
                try
                {
                    await Task.Delay(-1, ct);
                }
                finally { released = true; }
            }, stop.Token));
            That(released && radio.Pending == 0 && commands.SequenceEqual(new[] { 30, 8, 5 }));
        });
        Case("Group / radio loss cancels a running station", async () =>
        {
            var (group, radio, commands) = Setup(new(), c => c switch { 30 => Info(), 8 => Make(), _ => null });
            bool closed = false;
            var ex = await RejectAsync<ShareException>(() => group.RunAsync(Local, 0, async (_, _, ct) =>
            {
                radio.Incoming.Writer.TryComplete();
                try
                {
                    await Task.Delay(-1, ct);
                }
                finally { closed = true; }
            }, default));
            That(closed && ex.Fault == Fault.RadioLost && radio.Pending == 0 && commands.Count == 3);
        });
    }
}
