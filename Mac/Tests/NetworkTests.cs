using static GroupTests;
using static TestStation;

internal static class NetworkTests
{
    private static Task Use(TestStation wifi, Func<StationLink, CancellationToken, Task> body, MemoryVault? vault = null,
        bool automatic = false, CancellationToken token = default, Station? before = null)
        => new StationManager(wifi, new(vault ?? new())).UseAsync(before ?? wifi.Now, Sample, automatic, new Observer(), body, token);
    private static async Task Connect(TestStation wifi, Modem modem, SyntheticInternet transport, Observer log, Fault expected = Fault.None)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var cell = new CellularSession(new(transport), log);
        var session = Use(wifi, (link, ct) => cell.RunAsync(link, modem, ct), token: stop.Token);
        if (expected != Fault.None)
        {
            var error = await RejectAsync<ShareException>(() => session);
            That(error.Fault == expected);
        }
        else
        {
            That(!session.IsCompleted && log.Events[^1].Phase is Phase.Online or Phase.LinkOnly);
            stop.Cancel();
            await RejectAsync<OperationCanceledException>(() => session);
        }
    }
    internal static void Add()
    {
        Test("Station / concurrent menu refresh and close do not revive a previous session", () =>
        {
            var cell = new CellularSession(new(new SyntheticInternet()), new Observer());
            Parallel.For(0, 256, i =>
            {
                if (i % 31 == 0) cell.Dispose();
                else cell.Recheck(i % 2 == 0);
            });
            cell.Recheck(true);
            cell.Dispose();
        });
        Case("DNS / only a verified phone resolver is installed, rechecked and restored", async () =>
        {
            var old = IPAddress.Parse("9.9.9.9");
            var wifi = new TestStation { Servers = [old] };
            var net = new SyntheticInternet { OnlyResolver = Resolver };
            List<LinkEvent> trace = [];
            var log = new Observer { Trace = (kind, _) => trace.Add(kind) };
            var modem = new Modem();
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var session = Use(wifi, (link, ct) => new CellularSession(new(net), log, true)
                .RunAsync(link, modem, ct), token: stop.Token);
            try
            {
                if (session.IsCompleted) await session;
                That(log.Events.Last().Phase == Phase.Online && wifi.Servers.SequenceEqual(new[] { Resolver }));
                That(wifi.ApplyCount == 1 && wifi.Activations == 1 && net.TlsCalls == 3);
                That(trace.Count(k => k == LinkEvent.PhoneResolverVerified) == 1 &&
                    trace.Count(k => k == LinkEvent.DnsVerified) == 2 && trace.Count(k => k == LinkEvent.HttpsVerified) == 2);
                That(trace.IndexOf(LinkEvent.PhoneResolverVerified) < trace.IndexOf(LinkEvent.DnsActivated));
                That(trace.IndexOf(LinkEvent.DnsActivated) < trace.IndexOf(LinkEvent.DnsVerified));
                That(log.Events.Count(x => x.Phase == Phase.AuthorizeRoute) == 1);
            }
            finally { stop.Cancel(); }
            await RejectAsync<OperationCanceledException>(() => session);
            That(wifi.Now == Previous && wifi.Servers.SequenceEqual(new[] { old }) &&
                wifi.Actions.SequenceEqual(new[] { "join", "add Dns", "remove Dns", "leave", "rejoin" }));
        });
        Case("DNS / an answer outside the public Internet, failed TLS or missing system resolution is not Online", async () =>
        {
            foreach (string kind in new[] { "private", "timeout", "tls", "system" })
            {
                var old = IPAddress.Parse("9.9.9.9");
                var wifi = new TestStation { Servers = [old] };
                var net = new SyntheticInternet { OnlyResolver = Resolver, DnsFail = kind == "timeout",
                    PrivateAnswer = kind == "private", TlsFail = kind == "tls", SystemDnsFail = kind == "system" };
                var log = new Observer();
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                var cell = new CellularSession(new(net), log, true);
                var session = Use(wifi, (link, ct) => cell.RunAsync(link, new Modem(), ct), token: stop.Token);
                try
                {
                    if (session.IsCompleted) await session;
                    That(log.Events.Last() is { Phase: Phase.LinkOnly, Fault: Fault.Dns });
                    That(wifi.ApplyCount == (kind == "system" ? 1 : 0));
                    That(!log.Events.Any(x => x.Phase == Phase.Online));
                }
                finally { stop.Cancel(); }
                await RejectAsync<OperationCanceledException>(() => session);
                That(wifi.Servers.SequenceEqual(new[] { old }) && wifi.Now == Previous);
            }
        });
        Case("DNS / another resolver winning the probe or consent race is never replaced", async () =>
        {
            foreach (bool duringApproval in new[] { false, true })
            {
                var previous = IPAddress.Parse("9.9.9.9");
                var installed = IPAddress.Parse("8.8.8.8");
                var wifi = new TestStation { Servers = [previous] };
                var net = new SyntheticInternet { OnlyResolver = Resolver };
                void Change() => wifi.Servers = [installed];
                if (duringApproval) wifi.OnAuthorize = _ => { Change(); return Task.CompletedTask; };
                else net.AfterTls = Change;
                var log = new Observer();
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                var session = Use(wifi, (link, ct) => new CellularSession(new(net), log, true)
                    .RunAsync(link, new Modem(), ct), token: stop.Token);
                try
                {
                    if (session.IsCompleted) await session;
                    That(log.Events.Last().Phase == Phase.LinkOnly && wifi.Activations == 0);
                    That(wifi.ApplyCount == (duringApproval ? 1 : 0) && wifi.Disposals == wifi.ApplyCount);
                }
                finally { stop.Cancel(); }
                await RejectAsync<OperationCanceledException>(() => session);
                That(wifi.Servers.SequenceEqual(new[] { installed }) && wifi.Now == Previous);
            }
        });
        Case("DNS / the resolver probe refuses an alternate route before requesting privileges", async () =>
        {
            var wifi = new TestStation { Servers = [IPAddress.Parse("9.9.9.9")], Detour = Resolver };
            var net = new SyntheticInternet { OnlyResolver = Resolver };
            var log = new Observer();
            var fail = await RejectAsync<ShareException>(() => Use(wifi, (link, ct) =>
                new CellularSession(new(net), log, true).RunAsync(link, new Modem(), ct)));
            That(fail.Route == new RouteDetails(RouteTarget.Dns, RouteState.Tunnel) && wifi.ApplyCount == 0);
            That(wifi.Now == Previous && !log.Events.Any(e => e.Phase == Phase.Online));
        });
        Case("Station / DHCP with distinct control and data sources; two verified HTTPS sites", async () =>
        {
            IPAddress data = IPAddress.Parse("192.168.49.128");
            var wifi = new TestStation { Addresses = [Client, data], Source = data };
            var net = new Modem();
            var probe = new SyntheticInternet();
            var log = new Observer();
            await Connect(wifi, net, probe, log);
            That(wifi.Now == Previous && wifi.ApplyCount == 0 && wifi.Actions.SequenceEqual(new[] { "join", "leave", "rejoin" }));
            That(net.Source!.Address.Equals(data) && probe.ObservedSource!.Equals(data) && net.Source.InterfaceIndex == 4);
            That(probe.Sites.Count == 2 && log.Events[^1].Phase == Phase.Online && log.Samples.Count == 1);
        });
        Case("Station / no DHCP, address plus default plus DNS, exact reverse cleanup", async () =>
        {
            var wifi = new TestStation { Addresses = [], Servers = [], Route = null };
            var log = new Observer();
            await Connect(wifi, new(), new(), log);
            That(log.Events[^1].Phase == Phase.Online);
            That(wifi.Actions.SequenceEqual(new[] { "join", "add Address", "add Gateway", "add Dns", "remove Dns", "remove Gateway", "remove Address", "leave", "rejoin" }));
            That(wifi.Now == Previous && wifi.Addresses.Count == 0 && wifi.Servers.Length == 0 && wifi.Route == null);
        });
        Case("Station / phone not granting a data call cannot authorize a default route", async () =>
        {
            var wifi = new TestStation { Servers = [], Route = null };
            var net = new Modem();
            net.Reply = net.Reply with
            {
                Active = 0
            };
            var probe = new SyntheticInternet();
            await Connect(wifi, net, probe, new(), Fault.MobileConfiguration);
            That(net.Source == null && probe.DnsCalls == 0 && wifi.ApplyCount == 0 && wifi.Now == Previous);
        });
        Case("Station / peer route refusal occurs before any gateway or DNS changes", async () =>
        {
            var wifi = new TestStation { Addresses = [], Servers = [], Route = null };
            var modem = new Modem { Result = -3 };
            var internet = new SyntheticInternet();
            await Connect(wifi, modem, internet, new(), Fault.RouteDenied);
            That(wifi.ApplyCount == 1 && wifi.Addresses.Count == 0 && wifi.Now == Previous && internet.DnsCalls == 0);
        });
        Case("Station / never claim success for VPN, Ethernet or a detour to one destination", async () =>
        {
            foreach (var wifi in new TestStation[]{
                new(){Route=new("utun1",null)},new(){Route=new("en4",Sample.OwnerIp)},new(){Route=new("en0",Resolver)},
                new(){Detour=IPAddress.Parse("8.8.8.1")},new(){Detour=Resolver}})
            {
                var probe = new SyntheticInternet();
                var log = new Observer();
                await Connect(wifi, new(), probe, log, Fault.OtherRoute);
                That(!log.Events.Any(x => x.Phase == Phase.Online) && wifi.Now == Previous && probe.TlsCalls == 0);
            }
        });
        Case("Station / conflicting subnet, Ethernet, and split-tunnel VPN leave Wi-Fi untouched", async () =>
        {
            foreach (var wifi in new TestStation[]{new(){Conflict=true},new(){Route=new("en3",Resolver)},
                new(){Detour=StationLink.Sentinel},new(){Detour=Sample.OwnerIp}})
            {
                var vault = new MemoryVault();
                var error = await RejectAsync<ShareException>(() => Use(wifi, (_, _) => throw new Exception(), vault));
                That(error.Fault is Fault.AddressConflict or Fault.OtherRoute);
                That(wifi.Now == Previous && wifi.Actions.Count == 0 && vault.Data.Count == 0);
            }
        });
        Case("Station / lost temporary helper cancels active work and rejoins Wi-Fi", async () =>
        {
            var wifi = new TestStation { Addresses = [] };
            bool released = false;
            var error = await RejectAsync<ShareException>(() => Use(wifi, async (_, token) =>
            {
                wifi.HelperExited = true;
                try
                {
                    await Task.Delay(Timeout.Infinite, token);
                }
                finally { released = true; }
            }));
            That(released && error.Fault == Fault.HelperExited && wifi.Now == Previous && wifi.Addresses.Count == 0);
        });
        Case("Station / automatic reconnect needs an idle Wi-Fi interface and no other route", async () =>
        {
            var wifi = new TestStation { Route = null };
            var client = new MobileClient(new(new MemoryVault()), new ScriptRadio(), new PairedProtocol(), wifi, new(new SyntheticInternet()), 501);
            That(!await client.OfflineAsync(default));
            wifi.Now = Empty;
            That(await client.OfflineAsync(default));
            wifi.Route = new PathInfo("en4", Resolver);
            That(!await client.OfflineAsync(default));
            That(wifi.Actions.Count == 0 && wifi.ApplyCount == 0);
        });
        Case("Station / recheck route after HTTPS and refuse a late change", async () =>
        {
            var wifi = new TestStation();
            var transport = new SyntheticInternet { AfterTls = () => wifi.Route = new("en9", Sample.OwnerIp) };
            await Connect(wifi, new(), transport, new(), Fault.OtherRoute);
            That(transport.TlsCalls == 1 && wifi.Now == Previous && wifi.Route!.Interface == "en9");
        });
        Case("Station / unreachable, private or single-site results are link only", async () =>
        {
            foreach (var probe in new SyntheticInternet[]{
                new(){DnsFail=true},new(){PrivateAnswer=true},new(){SameAnswer=true},new(){OneSiteOnly=true},new(){TlsFail=true}})
            {
                var log = new Observer();
                await Connect(new(), new(), probe, log);
                That(log.Events[^1].Phase == Phase.LinkOnly && log.Events[^1].Fault is Fault.Https or Fault.Dns);
                if (probe.PrivateAnswer)
                    That(probe.TlsCalls == 0);
            }
        });
        Case("Station / on-demand retest recovers without a second route request", async () =>
        {
            var wifi = new TestStation();
            var modem = new Modem();
            var log = new Observer();
            var net = new SyntheticInternet { DnsFail = true };
            var cell = new CellularSession(new(net), log);
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var session = Use(wifi, (link, ct) => cell.RunAsync(link, modem, ct), token: stop.Token);
            That(log.Events[^1].Phase == Phase.LinkOnly);
            net.DnsFail = false;
            cell.Recheck();
            while (true)
            {
                lock (log.Events)
                    if (log.Events[^1].Phase == Phase.Online)
                        break;
                await Task.Delay(10, stop.Token);
            }
            stop.Cancel();
            await RejectAsync<OperationCanceledException>(() => session);
            That(log.Events.Count(x => x.Phase == Phase.AuthorizeRoute) == 1 && wifi.Now == Previous);
        });
        Case("Station / an existing resolver is replaced only on request, then restored", async () =>
        {
            IPAddress previous = IPAddress.Parse("9.9.9.9");
            var wifi = new TestStation { Servers = [previous] };
            var net = new SyntheticInternet { OnlyResolver = Resolver };
            var log = new Observer();
            var cell = new CellularSession(new(net), log);
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var session = Use(wifi, (link, ct) => cell.RunAsync(link, new Modem(), ct), token: stop.Token);
            That(log.Events[^1] is { Phase: Phase.LinkOnly, Fault: Fault.Dns, CanUsePhoneDns: true } && wifi.ApplyCount == 0);
            cell.Recheck(true);
            while (true)
            {
                lock (log.Events)
                    if (log.Events[^1].Phase == Phase.Online)
                        break;
                await Task.Delay(10, stop.Token);
            }
            That(wifi.ApplyCount == 1 && wifi.Servers.Contains(Resolver));
            stop.Cancel();
            await RejectAsync<OperationCanceledException>(() => session);
            That(wifi.Servers.SequenceEqual(new[] { previous }) && wifi.Now == Previous);
        });
        Case("Station / automatic sessions cannot replace DNS on failed tests", async () =>
        {
            var wifi = new TestStation { Now = Empty };
            var log = new Observer();
            var cell = new CellularSession(new(new SyntheticInternet { DnsFail = true }), log);
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var session = Use(wifi, (link, ct) => cell.RunAsync(link, new Modem(), ct), automatic: true, token: stop.Token);
            That(log.Events[^1] is { Phase: Phase.LinkOnly, CanUsePhoneDns: false });
            stop.Cancel();
            await RejectAsync<OperationCanceledException>(() => session);
            That(wifi.ApplyCount == 0 && wifi.Now == Empty);
        });
        Case("Station / admin refusal restores the previous network", async () =>
        {
            var wifi = new TestStation { Addresses = [], RejectAdmin = true };
            await Connect(wifi, new(), new(), new(), Fault.AdminDenied);
            That(wifi.Now == Previous && wifi.ApplyCount == 1);
        });
        Case("Station / joining failure restores preferred network and clears recovery", async () =>
        {
            var wifi = new TestStation { RefuseJoin = true };
            var vault = new MemoryVault();
            var error = await RejectAsync<ShareException>(() => Use(wifi, (_, _) => throw new Exception(), vault));
            That(error.Fault == Fault.Associate && wifi.Now == Previous && !vault.Data.ContainsKey(Slot.Recovery));
        });
        Case("Station / handoff to a manually selected network is never undone", async () =>
        {
            var wifi = new TestStation();
            await Use(wifi, (_, _) => { wifi.Now = Other; return Task.CompletedTask; });
            That(wifi.Now == Other && wifi.Actions.SequenceEqual(new[] { "join" }));
            var e = await RejectAsync<ShareException>(() => Use(wifi, (_, _) => Task.CompletedTask, before: Previous));
            That(e.Fault == Fault.WrongNetwork && wifi.Actions.Count == 1);
        });
        Case("Station / recovery is recorded before joining and contains no group password", async () =>
        {
            var wifi = new TestStation();
            var vault = new MemoryVault();
            wifi.OnJoin = () =>
            {
                string serialized = Encoding.UTF8.GetString(vault.Data[Slot.Recovery]);
                That(!serialized.Contains(Sample.Password) && !serialized.Contains("Password"));
                That(new Registry(vault).ReadRecovery()!.Original == Previous.Ssid);
            };
            await Use(wifi, (_, _) => Task.CompletedTask, vault);
            That(vault.Data.Count == 0);
        });
        Case("Station / failed restoration is visible and retried after reopening", async () =>
        {
            var wifi = new TestStation { FailRejoin = true };
            var vault = new MemoryVault();
            var ex = await RejectAsync<ShareException>(() => Use(wifi, (_, _) => Task.CompletedTask, vault));
            That(ex.Fault == Fault.Restore && vault.Data.ContainsKey(Slot.Recovery));
            wifi.FailRejoin = false;
            await new StationManager(wifi, new(vault)).RecoverAsync(default);
            That(wifi.Now == Previous && vault.Data.Count == 0);
        });
        Case("Station / crash recovery releases only our association", async () =>
        {
            foreach (var now in new[] { Active, Empty, Previous, Other })
            {
                var wifi = new TestStation { Now = now };
                var vault = new MemoryVault();
                var registry = new Registry(vault);
                registry.SaveRecovery(new(Previous.Name, Previous.Ssid, Previous.Bssid, Sample.Ssid, Sample.Bssid));
                await new StationManager(wifi, registry).RecoverAsync(default);
                That(wifi.Now == (now == Other ? Other : Previous) && vault.Data.Count == 0);
                That(wifi.Actions.Contains("leave") == (now == Active));
            }
        });
        Case("Station / a cleanup error does not skip subsequent cleanup", async () =>
        {
            var wifi = new TestStation { Addresses = [], Servers = [], Route = null, FailUndo = true };
            var ex = await RejectAsync<ShareException>(() => Use(wifi, async (link, token) =>
            {
                await link.SelectSourceAsync(token);
                await link.ConfigureAsync(new Modem().Reply, token);
            }));
            That(ex.Fault == Fault.Restore && wifi.Now == Previous && wifi.Addresses.Count == 0 && wifi.Route == null);
        });
        Case("Station / no implicit administrator dialog during automatic reconnect", async () =>
        {
            var wifi = new TestStation { Now = Empty, Addresses = [] };
            var ex = await RejectAsync<ShareException>(() => Use(wifi, (_, _) => Task.CompletedTask, automatic: true));
            That(ex.Fault == Fault.AutomaticSuspended && wifi.Now == Empty && wifi.ApplyCount == 0);
        });
        Test("Station / macOS route and scutil resolver snapshots", () =>
        {
            PathInfo Parse(string text) => MacRoute.Parse(new(0, text), RouteTarget.Default)!;
            var path = Parse("  route to: default\n  gateway: 192.168.49.1\n  interface: en0\n  flags: <UP,GATEWAY,DONE,STATIC>\n");
            That(path.Matches("en0", Sample.OwnerIp));
            That(Parse("  gateway: link#5\n interface: en0\n flags: <UP,DONE>").Gateway == null);
            Reject<ShareException>(() => Parse("unreadable"));
            var dns = MacStation.ParseDns("DNS configuration\nresolver #1\n  nameserver[0] : 223.5.5.5\n  nameserver[1] : ::1\nresolver #2\n  domain : local\n  nameserver[0] : 10.0.0.2\nDNS configuration (for scoped queries)\nresolver #1\n  nameserver[0] : 9.9.9.9\n");
            That(dns.SequenceEqual(new[] { Resolver }));
        });
        Test("Station / public IPv4 and authenticated HTTP status checks", () =>
        {
            foreach (string ip in new[] { "0.0.0.0", "10.1.1.1", "127.0.0.1", "192.168.1.1", "224.2.3.4", "::1", "198.51.100.8", "203.0.113.2" })
                That(!InternetCheck.PublicDestination(IPAddress.Parse(ip)));
            That(InternetCheck.PublicDestination(Resolver));
            That(DirectInternet.ValidStatus("HTTP/1.1 204 OK") && DirectInternet.ValidStatus("HTTP/1.0 301 Redirect"));
            That(!DirectInternet.ValidStatus("HTTP/1.1 503 ERROR") && !DirectInternet.ValidStatus("blocked 200"));
        });
        Case("Station / validate each fixed macOS shell program without changing network state", async () =>
        {
            foreach (var kind in Enum.GetValues<Adjustment>())
            {
                var change = new Change(kind, "en0", Client, Sample.OwnerIp, [Resolver]);
                var id = Guid.NewGuid();
                string shell = TemporaryChange.Shell(change, 321, id);
                That(!shell.Contains(Sample.Password) && !shell.Contains(Sample.Ssid) && shell.Contains("trap cleanup EXIT"));
                var parse = await MacTool.RunAsync("/bin/sh", ["-n"], default, shell);
                That(parse.ExitCode == 0);
                Reject<ShareException>(() => TemporaryChange.Shell(change with { Name = "en0 extra" }, 321, id));
                Reject<ShareException>(() => TemporaryChange.Shell(change with { Gateway = Resolver }, 321, id));
                Reject<ShareException>(() => TemporaryChange.Shell(change with { Dns = [IPAddress.Loopback] }, 321, id));
            }
        });
    }
}
