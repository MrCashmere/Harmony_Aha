using System.Runtime.InteropServices;

// Only run from test-bluetooth.sh in its own process. Real Bluetooth.cs,
// P/Invoke, ARC, callbacks and packet framing, without a live Bluetooth radio.
internal static class NativeRadioTests
{
    private enum Step
    {
        Pump, ListPaired, CompleteScan, FreeInquiry, Connect, VerifyClosed,
        HoldStop, AfterStop, ExistingChannel, StallLink, StallService, StallChannel, RejectChannel, EarlyData
    }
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
        Case("NativeRadio / cancelled scan, 900 ms handoff and open channel without callback", async () =>
        {
            using var stop = new CancellationTokenSource();
            var cancelled = client.SearchAsync(DiscoveryMode.Nearby, _ => { }, stop.Token);
            drive(Step.HoldStop);
            stop.Cancel();
            await RejectAsync<OperationCanceledException>(() => cancelled);
            drive(Step.AfterStop);
            var feedback = new Observer();
            var connecting = radio.ConnectAsync(phone, default, feedback);
            drive(Step.Pump);
            That(!connecting.IsCompleted && feedback.Events.Single().Phase == Phase.WaitingForInquiry);
            drive(Step.FreeInquiry);
            drive(Step.ExistingChannel);
            using (await connecting)
            {
                That(feedback.Events.Select(e => e.Phase).SequenceEqual(new[]
                {
                    Phase.WaitingForInquiry, Phase.QueryingService, Phase.OpeningRfcomm, Phase.RadioReady
                }));
            }
            drive(Step.VerifyClosed);
        });
        Case("NativeRadio / split first frame survives early data, delayed MTU and duplicate readiness", async () =>
        {
            var log = new Observer();
            var opening = radio.ConnectAsync(phone, default, log);
            drive(Step.EarlyData);
            using (var stream = await opening)
            {
                var packet = await stream.ReadFrameAsync(TimeSpan.FromSeconds(2));
                That(packet.Module == 13 && packet.Sequence == 11 && packet.Payload.SequenceEqual("test"u8.ToArray()));
                That(log.Events.Count(x => x.Phase == Phase.RadioReady) == 1);
            }
            drive(Step.VerifyClosed);
        });
        foreach (var (step, last, fault) in new[]
        {
            (Step.StallLink, Phase.LinkingRadio, Fault.RadioLinkTimeout),
            (Step.StallService, Phase.TargetingService, Fault.ServiceTimeout),
            (Step.StallChannel, Phase.OpeningRfcomm, Fault.ChannelTimeout),
            (Step.RejectChannel, Phase.OpeningRfcomm, Fault.RadioOpen)
        })
        {
            Case($"NativeRadio / {step} reports the exact step and system status", async () =>
            {
                var feedback = new Observer();
                var pairing = client.PairAsync(phone, feedback, default);
                drive(step);
                var failure = await RejectAsync<ShareException>(() => pairing);
                That(failure.Fault == fault && feedback.Events.Last().Phase == last);
                That(failure.PeerCode == null && failure.NativeStatus ==
                    (step == Step.RejectChannel ? unchecked((int)0xE00002BC) : null));
                That(feedback.Events.All(e => e.Phase != Phase.EnterPin) && client.Saved() == null);
                drive(step is Step.StallChannel or Step.RejectChannel ? Step.VerifyClosed : Step.Pump);
            });
        }
    }
}
