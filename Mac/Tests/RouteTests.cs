using static GroupTests;
using static TestStation;

internal static class RouteTests
{
    private const string NoEntry = "route: writing to routing socket: not in table";
    private const string Direct = """
           route to: 192.168.49.1
        destination: 192.168.49.0
               mask: 255.255.255.0
          interface: en0
              flags: <UP,DONE,CLONING,STATIC>
         recvpipe  sendpipe  ssthresh  rtt,msec    rttvar  hopcount  mtu     expire
                0         0         0         0         0         0   1500         0
        """;
    private const string Gateway = """
           route to: default
        destination: default
               mask: default
            gateway: 192.168.49.1
          interface: en0
              flags: <UP,GATEWAY,DONE,STATIC,PRCLONING,GLOBAL>
        """;
    private static readonly CommandResult Missing = new(0, "", NoEntry + "\n");
    private static readonly Offer Fixed = Sample with { Dhcp = false };

    // Static group with no existing phone subnet or default after association.
    // The kernel route lookup is modelled using Darwin's exit status AND both
    // command streams. It is intentionally not just a pre-parsed null.
    internal static TestStation StaticPhone()
    {
        var wifi = new TestStation { Addresses = [], Route = null, Servers = [] };
        wifi.RouteCommand = (ip, target) =>
        {
            if (wifi.Now == Previous)
                return new(0, Gateway.Replace("192.168.49.1", "10.1.2.1"));
            if (ip?.Equals(Sample.OwnerIp) == true)
            {
                That(target == RouteTarget.Phone);
                return wifi.Addresses.Contains(Client) ? new(0, Direct) : Missing;
            }
            That((ip == null) == (target == RouteTarget.Default));
            return wifi.Route == null ? Missing : new(0, Gateway);
        };
        return wifi;
    }
    internal static void CheckReleased(TestStation wifi, Observer log, bool early = false)
    {
        That(wifi.Actions.SequenceEqual(new[] { "join", "add Address", "add Gateway", "add Dns",
            "remove Dns", "remove Gateway", "remove Address", "leave", "rejoin" }));
        That(wifi.Now == Previous && wifi.Route == null && wifi.Addresses.Count == 0 && wifi.Servers.Length == 0);
        That(wifi.ApplyCount == 3 && wifi.Activations == 3 && wifi.Disposals == 3);
        That(log.Events.Any(e => e.Phase == (early ? Phase.ApplyAddress : Phase.AuthorizeAddress) &&
            e.Address is { HasProposal: true, DhcpRequested: false } details && details.Preauthorized == early &&
            e.Route is { Target: RouteTarget.Phone, State: RouteState.Missing }));
        That(log.Events.Any(e => e.Phase == Phase.Online) && log.Events[^1].Phase == Phase.Restoring);
        That(log.Events.All(e => e.Fault == Fault.None));
    }
    private static Task Use(TestStation wifi, Func<StationLink, CancellationToken, Task> next, Observer? log = null) =>
        new StationManager(wifi, new(new MemoryVault())).UseAsync(wifi.Now, Fixed, false, log ?? new(), next, default);

    internal static void Add()
    {
        Case("Route / actual zero process exit with a no-entry warning only on stderr", async () =>
        {
            var command = await MacTool.RunAsync("/bin/sh", ["-c", "echo 'route: writing to routing socket: not in table' >&2; exit 0"],
                default, captureError: true);
            That(command == Missing && command.ToString() == nameof(CommandResult));
            That(MacRoute.Parse(command, RouteTarget.Phone) == null);
            var discarded = await MacTool.RunAsync("/bin/sh", ["-c", "echo 'not logged' >&2"], default);
            That(discarded.Error.Length == 0 && discarded.Output.Length == 0);
        });
        Test("Route / explicit Darwin misses for IPv4 default, public and phone lookups", () =>
        {
            foreach (var result in new CommandResult[] { Missing, new(1, "", NoEntry), new(0, NoEntry),
                new(0, "", "route: writing to routing socket: Network is unreachable\r\n"),
                new(0, "", "route: writing to routing socket: No such process"),
                new(0, "   route to: default\n", "route: message indicates error 3: No such process"),
                new(0, "   route to: 192.168.49.1\n", "route: message indicates error 51: Network is unreachable") })
                foreach (var target in Enum.GetValues<RouteTarget>())
                    That(MacRoute.Parse(result, target) == null);
        });
        Test("Route / successful Darwin direct and gateway paths, link layer and tunnel interface", () =>
        {
            var via = MacRoute.Parse(new(0, Gateway.Replace("\n", "\r\n")), RouteTarget.Default);
            That(via!.Matches("en0", Sample.OwnerIp));
            var direct = MacRoute.Parse(new(0, Direct), RouteTarget.Phone);
            That(direct is { Interface: "en0", Gateway: null });
            foreach (var link in new[] { "link#5", "a:b:c:12:34:ef" })
                That(MacRoute.Parse(new(0, "gateway: " + link + "\n" + Direct), RouteTarget.Phone) == direct);
            var tunnel = MacRoute.Parse(new(0, Gateway.Replace("en0", "utun3")), RouteTarget.Internet);
            That(tunnel!.Interface == "utun3" && tunnel.ToString() == nameof(PathInfo));
        });
        Test("Route / empty, denied, partial, contradictory and malformed results fail closed", () =>
        {
            foreach (var cmd in new CommandResult[] { new(0, ""), new(1, ""), new(77, "", NoEntry), new(0, "route to: default"),
                new(0, "", "route: writing to routing socket: Operation not permitted"), new(1, "", "Permission denied"),
                new(0, Gateway, NoEntry), new(0, Gateway, "unexpected warning"), new(1, Gateway),
                new(0, "gateway: 192.168.49.1"), new(0, "interface: en0"), new(0, Direct.Replace("STATIC>", "")),
                new(0, "interface: en0 extra"), new(0, "interface: en0\ninterface: en3"),
                new(0, "interface: en0\ngateway: malformed"), new(0, Direct + "\ngateway: 0.0.0.0"),
                new(0, Gateway.Replace("gateway:", "unknown:")), new(0, Direct.Replace("UP,", "")),
                new(0, "", NoEntry + "\nroute: writing to routing socket: Permission denied") })
            {
                var ex = Reject<ShareException>(() => MacRoute.Parse(cmd, RouteTarget.Phone));
                That(ex.Fault == Fault.RouteUnreadable && ex.Route is { Target: RouteTarget.Phone });
                That(!ex.Message.Contains("192.168") && !ex.Message.Contains("utun"));
            }
        });
        Test("Route / reject and blackhole flags stop even on the selected interface", () =>
        {
            foreach (var flag in new[] { "REJECT", "BLACKHOLE" })
            {
                var problem = Reject<ShareException>(() => MacRoute.Parse(new(0, Direct.Replace("UP,", "UP," + flag + ",")), RouteTarget.Dns));
                That(problem.Fault == Fault.RouteBlocked && problem.Route is { Target: RouteTarget.Dns, State: RouteState.Blocked });
            }
        });
        Case("Route / incomplete interface is retried, cancellation and permission failures stay distinct", async () =>
        {
            int count = 0;
            var path = await MacRoute.ResolveAsync(RouteTarget.Phone, _ =>
                Task.FromResult(++count < 3 ? new CommandResult(0, "route to: target") : new(0, Direct)), default);
            That(count == 3 && path?.Interface == "en0");
            count = 0;
            var denied = await RejectAsync<ShareException>(() => MacRoute.ResolveAsync(RouteTarget.Default, _ =>
            {
                count++;
                return Task.FromResult(new CommandResult(0, "", "route: socket: Operation not permitted"));
            }, default));
            That(count == 1 && denied.Route is { Target: RouteTarget.Default, State: RouteState.Denied });
            var timeout = await RejectAsync<ShareException>(() => MacRoute.ResolveAsync(RouteTarget.Phone, _ =>
                throw new TimeoutException(), default));
            That(timeout.Route?.State == RouteState.Timeout);
            using var stop = new CancellationTokenSource();
            await RejectAsync<OperationCanceledException>(() => MacRoute.ResolveAsync(RouteTarget.Phone, _ =>
            {
                stop.Cancel();
                return Task.FromResult(Missing);
            }, stop.Token));
        });
        Case("Route / static phone after joining with no preexisting route reaches verified status and releases in reverse", async () =>
        {
            var wifi = StaticPhone();
            var log = new Observer();
            var session = new CellularSession(new(new SyntheticInternet()), log);
            await Use(wifi, async (link, token) =>
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
                var work = session.RunAsync(link, new Modem(), stop.Token);
                That(!work.IsCompleted && log.Events[^1].Phase == Phase.Online);
                stop.Cancel();
                await RejectAsync<OperationCanceledException>(() => work);
            }, log);
            CheckReleased(wifi, log);
        });
        Case("Route / preflight with no default is allowed, actual tunnel and wired paths are refused", async () =>
        {
            var wifi = new TestStation { Route = null, Now = Empty, RouteCommand = (_, _) => Missing };
            var stations = new StationManager(wifi, new(new MemoryVault()));
            That(await stations.PrepareAsync(true, default) == Empty);
            foreach (var (iface, expected) in new[] { ("utun4", RouteState.Tunnel), ("en4", RouteState.OtherInterface) })
            {
                foreach (var check in new[] { RouteTarget.Default, RouteTarget.Internet })
                {
                    wifi.RouteCommand = (_, target) => target == check ? new(0, Gateway.Replace("en0", iface)) : Missing;
                    var e = await RejectAsync<ShareException>(() => stations.PrepareAsync(false, default));
                    That(e.Fault == Fault.OtherRoute && e.Route == new RouteDetails(check, expected));
                    That(wifi.Actions.Count == 0 && wifi.ApplyCount == 0);
                }
            }
        });
        Case("Route / a missing phone path must appear after the alias or the client rolls back before TCP", async () =>
        {
            var wifi = StaticPhone();
            wifi.RouteCommand = (_, _) => Missing;
            var e = await RejectAsync<ShareException>(() => Use(wifi, (_, _) => throw new Exception("Unexpected TCP")));
            That(e.Fault == Fault.RouteMissing && e.Route is { Target: RouteTarget.Phone, State: RouteState.Missing });
            That(wifi.Waited == 1200 && wifi.Now == Previous && wifi.Addresses.Count == 0 && wifi.Disposals == 1);
        });
        Case("Route / missing information or an actual detour never permits an alias", async () =>
        {
            foreach (var (cmd, fault) in new[] {
                (new CommandResult(0, ""), Fault.RouteUnreadable),
                (new CommandResult(0, Direct.Replace("en0", "utun1")), Fault.AddressConflict),
                (new CommandResult(0, Direct.Replace("UP,", "UP,REJECT,")), Fault.RouteBlocked) })
            {
                var wifi = StaticPhone();
                wifi.RouteCommand = (_, target) => wifi.Now == Active && target == RouteTarget.Phone ? cmd : Missing;
                var e = await RejectAsync<ShareException>(() => Use(wifi, (_, _) => throw new Exception("Unexpected TCP")));
                That(e.Fault == fault && e.Route?.Target == RouteTarget.Phone);
                That(wifi.Now == Previous && wifi.ApplyCount == 0 && wifi.Activations == 0);
            }
        });
        Case("Route / a gateway installed during activation is adopted only if both paths match and never removed", async () =>
        {
            foreach (bool correct in new[] { true, false })
            {
                var wifi = new TestStation { Route = null };
                wifi.OnActivate = () => wifi.Route = new("en0", correct ? Sample.OwnerIp : Resolver);
                var task = Use(wifi, async (link, token) =>
                {
                    await link.SelectSourceAsync(token);
                    await link.ConfigureAsync(new Modem().Reply, token);
                });
                if (correct)
                    await task;
                else
                {
                    var e = await RejectAsync<ShareException>(() => task);
                    That(e.Fault == Fault.OtherRoute && e.Route?.State == RouteState.OtherGateway);
                }
                That(wifi.Route != null && wifi.Disposals == 1 && !wifi.Actions.Any(x => x.Contains("Gateway")));
            }
        });
        Case("Route / DHCP during approval may publish its default before its public path", async () =>
        {
            foreach (bool settles in new[] { true, false })
            {
                var wifi = new TestStation { Route = null };
                wifi.OnAuthorize = _ =>
                {
                    wifi.Route = new("en0", Sample.OwnerIp);
                    return Task.CompletedTask;
                };
                wifi.RouteCommand = (_, target) => target == RouteTarget.Phone ? new(0, Direct) :
                    wifi.Route == null || target == RouteTarget.Internet && (!settles || wifi.Waited < 300) ? Missing : new(0, Gateway);
                var task = Use(wifi, async (link, token) =>
                {
                    await link.SelectSourceAsync(token);
                    await link.ConfigureAsync(new Modem().Reply, token);
                });
                if (settles)
                    await task;
                else
                {
                    var e = await RejectAsync<ShareException>(() => task);
                    That(e.Fault == Fault.RouteMissing && e.Route?.Target == RouteTarget.Internet);
                }
                That(wifi.Waited == (settles ? 300 : 1000) && wifi.Activations == 0 && wifi.Disposals == 1);
                That(wifi.Route != null && wifi.Actions.SequenceEqual(new[] { "join", "leave", "rejoin" }));
            }
        });
        Case("Route / source selection detects a lost phone route or detour before the data request", async () =>
        {
            foreach (string reason in new[] { "missing", "tunnel", "source", "detached" })
            {
                var wifi = new TestStation { Route = null };
                var modem = new Modem();
                var task = Use(wifi, async (link, token) =>
                {
                    if (reason == "missing") wifi.OwnerPath = () => null;
                    if (reason == "tunnel") wifi.Detour = Sample.OwnerIp;
                    if (reason == "source") wifi.Source = null;
                    if (reason == "detached") wifi.Source = Resolver;
                    await new CellularSession(new(new SyntheticInternet()), new Observer()).RunAsync(link, modem, token);
                });
                var e = await RejectAsync<ShareException>(() => task);
                RouteState expected = reason switch
                {
                    "tunnel" => RouteState.Tunnel,
                    "detached" => RouteState.OtherSource,
                    _ => RouteState.Missing
                };
                That(e.Route == new RouteDetails(RouteTarget.Phone, expected));
                That(modem.Source == null && wifi.Now == Previous && wifi.ApplyCount == 0);
            }
        });
        Case("Route / new default and public destination can settle separately, never accept another source", async () =>
        {
            var wifi = new TestStation { Route = null };
            wifi.RouteCommand = (ip, target) => target == RouteTarget.Phone ? new(0, Direct) :
                wifi.Route == null || target == RouteTarget.Internet && wifi.Waited < 300 ? Missing : new(0, Gateway);
            await Use(wifi, async (link, token) =>
            {
                await link.SelectSourceAsync(token);
                await link.ConfigureAsync(new Modem().Reply, token);
                That(wifi.Waited == 300);
                wifi.Source = Resolver;
                var e = await RejectAsync<ShareException>(() => link.ConfirmPathAsync(Resolver, token, RouteTarget.Dns));
                That(e.Fault == Fault.OtherRoute && e.Route == new RouteDetails(RouteTarget.Dns, RouteState.OtherSource));
            });
            That(wifi.Route == null && wifi.Now == Previous);
        });
    }
}
