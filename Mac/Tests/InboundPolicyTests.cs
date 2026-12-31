internal static class InboundPolicyTests
{
    private const string Bundle = "/示例 files/CommShare is blocked.app";
    private const string Exe = Bundle + "/Contents/MacOS/CommShareMac";
    private const string Enabled = "Firewall is enabled. (State = 1)";
    private const string Regular = "Firewall has block all state set to disabled.";

    internal static void Add()
    {
        Case("Firewall / read-only checks use only app and executable paths and stop on a global result", async () =>
        {
            List<string[]> calls = [];
            string global = Enabled, all = Regular;
            Task<InboundPolicy> Read(string file = Exe)
            {
                calls.Clear();
                return MacInboundPolicy.InspectAsync(file, (args, _) =>
                {
                    calls.Add(args);
                    string answer = args switch
                    {
                        ["--getglobalstate"] => global,
                        ["--getblockall"] => all,
                        ["--getappblocked", Exe or Bundle] => $"Incoming connection to {args[1]} is permitted.",
                        _ => throw new Exception("Unexpected firewall command")
                    };
                    return Task.FromResult(new CommandResult(0, answer + "\n"));
                }, default);
            }
            That(await Read() == InboundPolicy.NoBlockReported && calls.Count == 4);
            That(calls[2][1] == Exe && calls[3][1] == Bundle);
            all = "Firewall is blocking all non-essential incoming connections.";
            That(await Read() == InboundPolicy.BlockAll && calls.Count == 2);
            global = "Firewall is blocking all non-essential incoming connections. (State = 2)";
            That(await Read() == InboundPolicy.BlockAll && calls.Count == 1);
            global = "Firewall is disabled. (State = 0)";
            That(await Read() == InboundPolicy.Off && calls.Count == 1);
            foreach (var unknown in new[] { "unknown", "Unsupported value (State = 2)", "Error (State = 0)" })
            {
                global = unknown;
                That(await Read() == InboundPolicy.Unknown && calls.Count == 1);
            }
            foreach (var path in new[] { "relative" + Exe, "/bin/dotnet", "/a\n" + Exe })
                That(await Read(path) == InboundPolicy.Unknown && calls.Count == 0);
        });
        Case("Firewall / a blocked binary or app is reported but another path or an ambiguous result is not", async () =>
        {
            Task<InboundPolicy> Read(string executable, string bundle) => MacInboundPolicy.InspectAsync(Exe, (args, _) =>
                Task.FromResult(new CommandResult(0, args switch
                {
                    ["--getglobalstate"] => Enabled,
                    ["--getblockall"] => Regular,
                    ["--getappblocked", Exe] => executable,
                    ["--getappblocked", Bundle] => bundle,
                    _ => throw new Exception("Unexpected request")
                })), default);
            That(await Read($"Incoming connection to {Exe} is blocked.", "") == InboundPolicy.AppBlocked);
            That(await Read($"Incoming connection to {Exe} is permitted.", $"Incoming connection to {Bundle} is blocked.") == InboundPolicy.AppBlocked);
            That(await Read("Incoming connection to /other is blocked.", "The application is not part of the firewall") == InboundPolicy.Unknown);
            That(await Read("", $"error\nIncoming connection to {Bundle} is blocked.") == InboundPolicy.Unknown);
            That(await Read("unexpected", "unexpected") == InboundPolicy.Unknown);
        });
        Case("Firewall / timeout, tool failure and edition differences cannot override the channel outcome", async () =>
        {
            foreach (var result in new[] { new CommandResult(1, Enabled), new CommandResult(0, Enabled, "denied"),
                new CommandResult(0, "unknown\n" + Enabled), new CommandResult(0, new string('x', 4097) + Enabled) })
                That(await MacInboundPolicy.InspectAsync(Exe, (_, _) => Task.FromResult(result), default) == InboundPolicy.Unknown);
            foreach (var failure in new Exception[] { new TimeoutException(), new IOException(), new UnauthorizedAccessException(),
                new System.ComponentModel.Win32Exception(), new ShareException(Fault.NativeUnavailable) })
                That(await MacInboundPolicy.InspectAsync(Exe, (_, _) => throw failure, default) == InboundPolicy.Unknown);
            using var stop = new CancellationTokenSource();
            await RejectAsync<OperationCanceledException>(() => MacInboundPolicy.InspectAsync(Exe, (_, token) =>
            {
                stop.Cancel();
                return Task.FromCanceled<CommandResult>(token);
            }, stop.Token));
        });
    }
}
