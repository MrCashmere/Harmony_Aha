internal static class RadioTests
{
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);
    private static RadioStream Pipe() => new(null, 127, (_, _) => Task.CompletedTask, () => { });
    internal static void Add()
    {
        Test("Protocol / upstream capability negotiation", CapabilityNegotiation.SelfTest);
        Test("Bluetooth / canonical radio addresses and display strings", () =>
        {
            That(Phone.Normalize("A3-10-20-aa-bb-cc") == "A3:10:20:AA:BB:CC");
            That(Phone.Normalize("02:00:00:00:00:00") == null);
            That(Phone.Normalize("not-valid") == null);
            That(Phone.SafeName("\r华为\n\u202e ABC") == "华为 ABC");
            That(Encoding.UTF8.GetByteCount(MacDeviceInfo.ProtocolName(new string('中', 60))) <= 127);
            That(MacDeviceInfo.ProtocolName("\r\t ") == "Mac");
        });
        Case("Bluetooth / every byte boundary and batched frames", async () =>
        {
            var f1 = new ConnectionFrame(13, 16, 0, Enumerable.Range(0, 255).Select(x => (byte)x).ToArray());
            var f2 = new ConnectionFrame(14, 18, 3, "second"u8.ToArray());
            byte[] encoded = [.. SoftBusFrames.Encode(f1), .. SoftBusFrames.Encode(f2)];
            for (int split = 0; split <= encoded.Length; split++)
            {
                using var radio = Pipe();
                That(radio.Post(encoded[..split]));
                That(radio.Post(encoded[split..]));
                var first = await radio.ReadFrameAsync(Second);
                var second = await radio.ReadFrameAsync(Second);
                That(first.Sequence == 16 && first.Payload.SequenceEqual(f1.Payload));
                That(second.Module == 14 && second.Payload.SequenceEqual(f2.Payload));
            }
        });
        Case("Bluetooth / only one reader, late data and EOF", async () =>
        {
            using var radio = Pipe();
            var first = radio.ReadFrameAsync(Second);
            await RejectAsync<InvalidOperationException>(() => radio.ReadFrameAsync(Second));
            foreach (var b in SoftBusFrames.Encode(new(13, 1, 0, "fragment"u8.ToArray())))
                That(radio.Post([b]));
            radio.End();
            That((await first).Payload.SequenceEqual("fragment"u8.ToArray()));
            await RejectAsync<EndOfStreamException>(() => radio.ReadFrameAsync(Second));
        });
        Case("Bluetooth / partial frame on disconnect and size limit", async () =>
        {
            using var radio = Pipe();
            byte[] bytes = SoftBusFrames.Encode(new(13, 100, 1, [9]));
            radio.Post(bytes[..^1]);
            radio.End();
            await RejectAsync<EndOfStreamException>(() => radio.ReadFrameAsync(Second));
            using var large = Pipe();
            bytes[23] = 0x7f;
            large.Post(bytes);
            await RejectAsync<InvalidDataException>(() => large.ReadFrameAsync(Second));
            using var overflowing = Pipe();
            That(!overflowing.Post(new byte[2097153]));
            await RejectAsync<EndOfStreamException>(() => overflowing.ReadFrameAsync(Second));
        });
        Case("Bluetooth / read cancellation leaves an orderly disconnect path", async () =>
        {
            using var radio = Pipe();
            using var cancel = new CancellationTokenSource();
            byte[] partial = SoftBusFrames.Encode(new(13, 2, 0, [1, 2, 3]))[..21];
            That(radio.Post(partial));
            var pending = radio.ReadFrameAsync(Timeout.InfiniteTimeSpan, cancel.Token);
            cancel.Cancel();
            await RejectAsync<OperationCanceledException>(() => pending);
            byte[] late = [4, 5, 6];
            That(radio.Post(late) && late.All(x => x == 0) && partial.All(x => x == 0));
            await RejectAsync<EndOfStreamException>(() => radio.ReadFrameAsync(Second));
            await radio.WriteFrameAsync(new(14, 2, 1, [1]), Second);
            That(radio.GetWriteStatistics().CompletedFrames == 1);
            radio.Dispose();
            That(!radio.Post([1]));
        });
        Case("Bluetooth / deadline closes the transport once", async () =>
        {
            int closed = 0;
            using var radio = new RadioStream(null, 23, (_, _) => Task.CompletedTask, () => closed++);
            await RejectAsync<TimeoutException>(() => radio.ReadFrameAsync(TimeSpan.FromMilliseconds(25)));
            radio.Dispose();
            That(closed == 1);
        });
        Case("Bluetooth / simultaneous frame writes do not interleave at small MTU", async () =>
        {
            using var dest = Pipe();
            using var radio = new RadioStream(123, 17, async (x, ct) =>
            {
                await Task.Yield();
                ct.ThrowIfCancellationRequested();
                That(x.Length <= 17);
                That(dest.Post(x.ToArray()));
            }, () => { });
            var tasks = Enumerable.Range(1, 20).Select(i => radio.WriteFrameAsync(new(14, i, 3,
                Enumerable.Repeat((byte)i, 196).ToArray()), TimeSpan.FromSeconds(5)));
            await Task.WhenAll(tasks);
            HashSet<long> seen = [];
            for (int i = 0; i < 20; i++)
            {
                var f = await dest.ReadFrameAsync(Second);
                That(seen.Add(f.Sequence) && f.Payload.All(x => x == f.Sequence));
            }
            That(radio.GetWriteStatistics() == new RfcommWriteStatistics(20, 4400, 260, 4400));
        });
        Case("Bluetooth / stalled write timeout and release", async () =>
        {
            int closed = 0;
            using var r = new RadioStream(null, 10, (_, ct) => Task.Delay(-1, ct), () => closed++);
            await RejectAsync<TimeoutException>(() => r.WriteFrameAsync(new(14, 2, 3, [1]), TimeSpan.FromMilliseconds(25)));
            That(closed == 1 && r.GetWriteStatistics().CompletedFrames == 0);
        });
        Test("Storage / binding round trip, wipe buffers, forget independently", () =>
        {
            var store = new MemoryVault();
            var registry = new Registry(store);
            using var pair = Fixture.Pair();
            registry.SaveProfile(pair);
            That(store.Last!.All(v => v == 0));
            using var actual = registry.ReadProfile()!;
            That(store.Last!.All(v => v == 0) && actual.Identity == pair.Identity && actual.Device == pair.Device);
            That(actual.Binding.OwnEd25519Seed.SequenceEqual(pair.Binding.OwnEd25519Seed));
            actual.Dispose();
            That(actual.Binding.OwnEd25519Seed.All(x => x == 0));
            registry.SaveRecovery(new("en0", "WLAN", "02:11:22:33:44:55", "TEST", "02:11:22:33:44:66"));
            registry.Forget();
            That(registry.ReadRecovery() != null && registry.ReadProfile() == null);
            registry.Restored();
            That(store.Data.Count == 0);
        });
        Test("Storage / invalid or corrupt metadata cannot replace a valid profile", () =>
        {
            var store = new MemoryVault();
            var registry = new Registry(store);
            using var profile = Fixture.Pair();
            registry.SaveProfile(profile);
            Reject<InvalidDataException>(() => registry.SaveProfile(profile with { Identity = Fixture.Identity() }));
            store.Unwritable = true;
            Reject<ShareException>(() => registry.SaveProfile(profile with { Automatic = true }));
            That(store.Last!.All(v => v == 0));
            using var original = registry.ReadProfile()!;
            That(!original.Automatic);
            store.Data[Slot.Profile] = "{}"u8.ToArray();
            That(Reject<ShareException>(() => registry.ReadProfile()).Fault == Fault.BadProfile);
            That(store.Last!.All(v => v == 0));
        });
    }
}
