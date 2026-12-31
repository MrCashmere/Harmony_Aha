using System.Runtime.InteropServices;

// Only run from test-bluetooth.sh in its own process. Real Bluetooth.cs,
// P/Invoke, ARC, callbacks and packet framing, without a live Bluetooth radio.
internal static class NativeRadioTests
{
    private enum Step { Pump, ListPaired, CompleteScan, FreeInquiry, Connect, VerifyClosed }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint Drive(Step command);
    internal static void Add()
    {
        var path = Environment.GetEnvironmentVariable("CS_TEST_BRIDGE");
        if (!Path.IsPathFullyQualified(path ?? ""))
            throw new InvalidOperationException("Run the native tests through Build/test-bluetooth.sh.");
        IntPtr library = NativeLibrary.Load(path!);
        var drive = Marshal.GetDelegateForFunctionPointer<Drive>(NativeLibrary.GetExport(library, "cs_fixture_step"));
        NativeLibrary.SetDllImportResolver(typeof(Bluetooth).Assembly, (name, _, _) =>
            name == Darwin.Lib ? library : IntPtr.Zero);
        var radio = new Bluetooth();
        var client = new MobileClient(new(new MemoryVault()), radio, new PairedProtocol(),
            new TestStation(), new(new SyntheticInternet()), 501);
        var phone = new Phone("02:11:22:33:44:55", "Phone", true);
        Case("NativeRadio / system list reaches managed code without starting device inquiry", async () =>
        {
            List<Phone> seen = [];
            var pending = client.SearchAsync(DiscoveryMode.SystemPaired, seen.Add, default);
            That(drive(Step.ListPaired) == 0);
            That((await pending).Single() == phone && seen.Single() == phone);
            drive(Step.Pump);
        });
        Case("NativeRadio / cancellation followed by paired selection ignores late callbacks", async () =>
        {
            using var stop = new CancellationTokenSource();
            List<Phone> seen = [];
            var cancelled = client.SearchAsync(DiscoveryMode.Nearby, seen.Add, stop.Token);
            That(drive(Step.Pump) == 1);
            stop.Cancel();
            await RejectAsync<OperationCanceledException>(() => cancelled);
            var retry = client.SearchAsync(DiscoveryMode.SystemPaired, seen.Add, default);
            That(drive(Step.ListPaired) == 1);
            That((await retry).Single() == phone);
            drive(Step.FreeInquiry);
            That(seen.Single() == phone);
        });
        Case("NativeRadio / duplicate discovery, immediate connection and framed channel echo", async () =>
        {
            List<Phone> seen = [];
            var scan = client.SearchAsync(DiscoveryMode.Nearby, seen.Add, default);
            That(drive(Step.Pump) == 2);
            GC.Collect();
            drive(Step.CompleteScan);
            var result = (await scan).Single();
            That(result == (phone with { SystemPaired = false }) && seen.Count == 2 && seen.All(x => x == result));
            var connecting = radio.ConnectAsync(result, default);
            drive(Step.FreeInquiry);
            drive(Step.Connect);
            using (var stream = await connecting)
            {
                var timeout = TimeSpan.FromSeconds(3);
                var packet = new ConnectionFrame(13, 7, 0, "loopback"u8.ToArray());
                var write = stream.WriteFrameAsync(packet, timeout);
                drive(Step.Pump);
                await write;
                var read = await stream.ReadFrameAsync(timeout);
                That(read.Sequence == 7 && read.Module == 13 && read.Payload.SequenceEqual(packet.Payload));
            }
            drive(Step.VerifyClosed);
        });
    }
}
