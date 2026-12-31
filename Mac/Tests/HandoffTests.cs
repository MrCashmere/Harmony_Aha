using static GroupTests;
using static TestStation;

internal static class HandoffTests
{
    private static readonly IPAddress OtherDns = IPAddress.Parse("9.9.9.9");
    private static Task Use(TestStation wifi, Func<StationLink, CancellationToken, Task> action)
        => new StationManager(wifi, new(new MemoryVault())).UseAsync(Previous, Sample, false, new Observer(), action, default);

    internal static void Add()
    {
        Case("Handoff / disappearance of the control address prevents a new data route on a different address", async () =>
        {
            var data = IPAddress.Parse("192.168.49.129");
            var wifi = new TestStation { Source = data, Addresses = [Client, data] };
            var modem = new Modem();
            var error = await RejectAsync<ShareException>(() => Use(wifi, async (link, ct) =>
            {
                That(link.ControlAddress.Equals(Client));
                wifi.Addresses.Remove(Client);
                await link.SelectSourceAsync(ct);
                await modem.ConfigurePeerRouteAsync(new(link.Name, data, Active.Index), ct);
            }));
            That(error.Fault == Fault.AddressLost && modem.Source == null && wifi.ApplyCount == 0 && wifi.Now == Previous);
        });
        Case("Handoff / an AP change during route lookup stops before the first DNS packet", async () =>
        {
            var wifi = new TestStation();
            var net = new SyntheticInternet();
            var error = await RejectAsync<ShareException>(() => Use(wifi, async (link, ct) =>
            {
                await link.SelectSourceAsync(ct);
                await link.ConfigureAsync(new Modem().Reply, ct);
                wifi.OnLookup = target => { if (target == RouteTarget.Dns) wifi.Now = Other; };
                await new InternetCheck(net).VerifyAsync(link, ct);
            }));
            That(error.Fault == Fault.NetworkChanged && net.DnsCalls == 0 && net.TlsCalls == 0);
            That(wifi.Now == Other && wifi.Actions.SequenceEqual(new[] { "join" }));
        });
        Case("Handoff / successful website probes cannot hide a late change of the system default", async () =>
        {
            var wifi = new TestStation();
            var net = new SyntheticInternet();
            net.AfterTls = () =>
            {
                if (net.TlsCalls == 2)
                    wifi.DefaultPath = () => new("en7", null);
            };
            var error = await RejectAsync<ShareException>(() => Use(wifi, async (link, ct) =>
            {
                await link.SelectSourceAsync(ct);
                await link.ConfigureAsync(new Modem().Reply, ct);
                await new InternetCheck(net).VerifyAsync(link, ct);
            }));
            That(error.Fault == Fault.OtherRoute && error.Route == new RouteDetails(RouteTarget.Default, RouteState.OtherInterface));
            That(net.TlsCalls == 2 && wifi.Now == Previous && wifi.ApplyCount == 0);
        });
        Case("Handoff / a new default during DNS approval prevents a write despite a specific public route", async () =>
        {
            var wifi = new TestStation { Servers = [] };
            wifi.OnAuthorize = _ =>
            {
                wifi.DefaultPath = () => new("utun8", null);
                return Task.CompletedTask;
            };
            var error = await RejectAsync<ShareException>(() => Use(wifi, async (link, ct) =>
            {
                await link.SelectSourceAsync(ct);
                await link.ConfigureAsync(new Modem().Reply, ct);
            }));
            That(error.Route == new RouteDetails(RouteTarget.Default, RouteState.Tunnel));
            That(wifi.Activations == 0 && wifi.Disposals == 1 && wifi.Now == Previous);
        });
        Case("Handoff / a resolver supplied by DHCP during automatic DNS setup is preserved", async () =>
        {
            var wifi = new TestStation { Servers = [] };
            wifi.OnAuthorize = _ => { wifi.Servers = [OtherDns]; return Task.CompletedTask; };
            await Use(wifi, async (link, ct) =>
            {
                await link.SelectSourceAsync(ct);
                await link.ConfigureAsync(new Modem().Reply, ct);
                That(wifi.Activations == 0 && wifi.Servers.SequenceEqual(new[] { OtherDns }));
                That(await link.CanUsePhoneDnsAsync(ct));
                wifi.OnAuthorize = null;
                await link.UsePhoneDnsAsync(ct);
                That(wifi.Activations == 1 && wifi.Servers.Contains(Resolver));
            });
            That(wifi.Disposals == 2 && wifi.Servers.SequenceEqual(new[] { OtherDns }));
        });
        Case("Handoff / late DHCP during DNS route checks avoids a prompt or a temporary override", async () =>
        {
            foreach (bool beforePrompt in new[] { true, false })
            {
                var wifi = new TestStation { Servers = [] };
                void Update(RouteTarget target)
                {
                    if (target != RouteTarget.Dns) return;
                    wifi.OnLookup = null;
                    wifi.Servers = [OtherDns];
                }
                if (beforePrompt) wifi.OnLookup = Update;
                else wifi.OnAuthorize = _ => { wifi.OnLookup = Update; return Task.CompletedTask; };
                await Use(wifi, async (link, ct) =>
                {
                    await link.SelectSourceAsync(ct);
                    await link.ConfigureAsync(new Modem().Reply, ct);
                    That(wifi.Activations == 0 && wifi.ApplyCount == (beforePrompt ? 0 : 1));
                    That(wifi.Servers.SequenceEqual(new[] { OtherDns }) && await link.CanUsePhoneDnsAsync(ct));
                });
                That(wifi.Servers.SequenceEqual(new[] { OtherDns }) && wifi.Disposals == wifi.ApplyCount);
            }
        });
        Case("Handoff / a default change while checking the last DNS route prevents a system write", async () =>
        {
            var wifi = new TestStation { Servers = [] };
            wifi.OnAuthorize = _ =>
            {
                wifi.OnLookup = target =>
                {
                    if (target == RouteTarget.Dns) wifi.DefaultPath = () => new("en7", null);
                };
                return Task.CompletedTask;
            };
            var error = await RejectAsync<ShareException>(() => Use(wifi, async (link, ct) =>
            {
                await link.SelectSourceAsync(ct);
                await link.ConfigureAsync(new Modem().Reply, ct);
            }));
            That(error.Route == new RouteDetails(RouteTarget.Default, RouteState.OtherInterface));
            That(wifi.Activations == 0 && wifi.Disposals == 1 && wifi.Now == Previous);
        });
        Case("Handoff / DHCP winning DNS approval never marks a nonexistent override as installed", async () =>
        {
            var wifi = new TestStation { Servers = [] };
            wifi.OnAuthorize = _ =>
            {
                wifi.Servers = [Resolver, IPAddress.Parse("1.1.1.1")];
                return Task.CompletedTask;
            };
            await Use(wifi, async (link, ct) =>
            {
                await link.SelectSourceAsync(ct);
                await link.ConfigureAsync(new Modem().Reply, ct);
                That(!await link.CanUsePhoneDnsAsync(ct) && wifi.Activations == 0);
                wifi.Servers = [OtherDns];
                That(await link.CanUsePhoneDnsAsync(ct));
            });
            That(wifi.Activations == 0 && wifi.Disposals == 1 && wifi.Servers.SequenceEqual(new[] { OtherDns }));
        });
        Case("Handoff / an active phone DNS beyond the first two resolvers can verify without a system write", async () =>
        {
            var wifi = new TestStation { Servers = [OtherDns, IPAddress.Parse("8.8.8.8"), Resolver] };
            var net = new SyntheticInternet { OnlyResolver = Resolver };
            await Use(wifi, async (link, ct) =>
            {
                await link.SelectSourceAsync(ct);
                await link.ConfigureAsync(new Modem().Reply with { Dnses = Resolver.ToString() }, ct);
                That(await new InternetCheck(net).VerifyAsync(link, ct) == Fault.None);
                That(net.Sites.Count == 2 && net.DnsCalls <= 4 && !await link.CanUsePhoneDnsAsync(ct));
            });
            That(wifi.Now == Previous && wifi.ApplyCount == 0 && wifi.Servers[0].Equals(OtherDns));
        });
        Case("Handoff / recovery leaves a replacement interface alone and keeps a pending recovery", async () =>
        {
            foreach (bool sameName in new[] { false, true })
            {
                var wifi = new TestStation { Now = Active };
                var vault = new MemoryVault();
                var registry = new Registry(vault);
                var recovery = new StationRecovery(Previous.Name, Previous.Ssid, Previous.Bssid, Sample.Ssid, Sample.Bssid);
                registry.SaveRecovery(recovery);
                var manager = new StationManager(wifi, registry);
                wifi.ReadStation = () => wifi.Now == Empty ? Empty with { Name = sameName ? Empty.Name : "en7", Index = 99 } : wifi.Now;
                var failure = await RejectAsync<ShareException>(() => manager.RecoverAsync(default));
                That(failure.Fault == Fault.Restore && wifi.Actions.SequenceEqual(new[] { "leave" }));
                That(registry.ReadRecovery() == recovery);
                wifi.ReadStation = null;
                await manager.RecoverAsync(default);
                That(wifi.Now == Previous && wifi.Actions.SequenceEqual(new[] { "leave", "rejoin" }) && registry.ReadRecovery() == null);
            }
        });
    }
}
