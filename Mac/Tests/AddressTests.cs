using System.Net.Sockets;
using static GroupTests;
using static TestStation;

internal static class AddressTests
{
    private static readonly IPAddress Dynamic = IPAddress.Parse("192.168.49.122");
    private static readonly Offer Fixed = Sample with { Dhcp = false };
    private static Task Use(TestStation wifi, Offer offer, Func<StationLink, Task> next,
        Observer? log = null, IAdjustment? ahead = null, CancellationToken token = default) =>
        new StationManager(wifi, new(new MemoryVault())).UseAsync(wifi.Now, offer, false, log ?? new(),
            (link, _) => next(link), token, ahead);
    private static Task Never(StationLink _) => throw new Exception("Unexpected activation");
    private static async Task Refused(TestStation wifi, Offer offer, Fault fault)
    {
        var e = await RejectAsync<ShareException>(() => Use(wifi, offer, Never));
        That(e.Fault == fault && wifi.Activations == 0);
    }
    internal static void Add()
    {
        Test("Address / V1 static, DHCP, missing and empty client addresses", () =>
        {
            var packet = Make();
            That(Parse(packet).Dhcp);
            packet["KEY_GROUP_CONFIG"] = packet["KEY_GROUP_CONFIG"]!.ToString()[..^1] + "0";
            That(Parse(packet) == Fixed);
            packet["KEY_GC_IP"] = "";
            That(Parse(packet) == Sample with { ClientIp = null });
            packet.Remove("KEY_GC_IP");
            That(Parse(packet) == Sample with { ClientIp = null });
            packet["KEY_GC_IP"] = "0.0.0.0";
            That(Reject<ShareException>(() => Parse(packet)).Fault == Fault.GroupInvalid);
        });
        Case("Address / use a verified OS-selected lease, including DHCP-only offers", async () =>
        {
            foreach (var offer in new[] { Sample, Sample with { ClientIp = null } })
            {
                var wifi = new TestStation { Addresses = [Dynamic], Source = Dynamic };
                var log = new Observer();
                await Use(wifi, offer, async link =>
                {
                    That(link.ControlAddress.Equals(Dynamic));
                    That((await link.SelectSourceAsync(default)).Address.Equals(Dynamic));
                }, log);
                That(wifi.ApplyCount == 0 && wifi.Waited == 0 && wifi.Now == Previous);
                That(log.Events.Any(e => e.Phase == Phase.ConfirmAddress && e.Address?.Source == AddressSource.Dhcp));
                string data = JsonSerializer.Serialize(log.Events);
                foreach (var sensitive in new[] { Sample.Ssid, Sample.Password, Sample.Bssid, Dynamic.ToString(), Client.ToString(), "en0" })
                    That(!data.Contains(sensitive));
            }
        });
        Case("Address / DHCP-only never invents an alias or reuses an old, off-subnet or unassigned source", async () =>
        {
            foreach (var wifi in new TestStation[]{
                new() { Addresses = [], Source = Dynamic },
                new() { Addresses = [Dynamic], Source = Client },
                new() { Addresses = [Dynamic], Source = Dynamic, PreviousAddresses = [Dynamic] },
                new() { Addresses = [Resolver], Source = Resolver },
                new() { Addresses = [IPAddress.Parse("169.254.1.2")], Source = IPAddress.Parse("169.254.1.2") } })
            {
                await Refused(wifi, Sample with { ClientIp = null }, Fault.DhcpTimeout);
                That(wifi.ApplyCount == 0 && wifi.Now == Previous && wifi.Waited == 5250);
            }
        });
        Case("Address / static offer skips DHCP wait, dynamic offer accepts a delayed lease", async () =>
        {
            var wifi = new TestStation { Addresses = [] };
            await Use(wifi, Fixed, link =>
            {
                That(link.ControlAddress.Equals(Client) && wifi.Waited == 0);
                return Task.CompletedTask;
            });
            That(wifi.Activations == 1 && wifi.Addresses.Count == 0);
            wifi = new TestStation { Addresses = [], Source = Dynamic };
            wifi.OnWait = () => { if (wifi.Waited == 750) wifi.Addresses.Add(Dynamic); };
            await Use(wifi, Sample, link =>
            {
                That(link.ControlAddress.Equals(Dynamic));
                return Task.CompletedTask;
            });
            That(wifi.ApplyCount == 0 && wifi.Waited == 750);
        });
        Case("Address / late DHCP before or during activation is never removed on disconnect", async () =>
        {
            foreach (bool during in new[] { false, true })
            {
                var wifi = new TestStation { Addresses = [] };
                if (during)
                    wifi.OnActivate = () => wifi.Addresses.Add(Client);
                else
                    wifi.OnAuthorize = _ => { wifi.Addresses.Add(Client); return Task.CompletedTask; };
                await Use(wifi, Sample, link =>
                {
                    That(link.ControlAddress.Equals(Client));
                    return Task.CompletedTask;
                });
                That(wifi.Activations == (during ? 1 : 0) && wifi.Disposals == 1 && wifi.Addresses.Single().Equals(Client));
                That(wifi.Actions.SequenceEqual(new[] { "join", "leave", "rejoin" }));
            }
        });
        Case("Address / manual switch or conflict while authorizing prevents a write", async () =>
        {
            var wifi = new TestStation { Addresses = [] };
            wifi.OnAuthorize = _ => { wifi.Now = Other; return Task.CompletedTask; };
            await Refused(wifi, Fixed, Fault.NetworkChanged);
            That(wifi.Now == Other && wifi.Actions.SequenceEqual(new[] { "join" }) && wifi.Disposals == 1);
            wifi = new TestStation { Addresses = [] };
            wifi.OnAuthorize = _ => { wifi.Conflict = true; return Task.CompletedTask; };
            await Refused(wifi, Fixed, Fault.AddressConflict);
            That(wifi.Now == Previous && wifi.Disposals == 1);
            wifi = new TestStation { Addresses = [] };
            wifi.OnAuthorize = _ => { wifi.Detour = Sample.OwnerIp; return Task.CompletedTask; };
            await Refused(wifi, Fixed, Fault.AddressConflict);
            That(wifi.Now == Previous && wifi.Disposals == 1);
        });
        Case("Address / intermittent CoreWLAN redaction and a settling private MAC after approval", async () =>
        {
            var wifi = new TestStation { Addresses = [] };
            wifi.OnAuthorize = _ =>
            {
                wifi.Now = Active with { Mac = "02:99:33:44:55:66" };
                int reads = 0;
                wifi.ReadStation = () => ++reads switch
                {
                    1 => throw new ShareException(Fault.WifiIdentity),
                    2 => Empty,
                    3 => Active with { Bssid = "" },
                    _ => wifi.Now
                };
                return Task.CompletedTask;
            };
            await Use(wifi, Fixed, link =>
            {
                That(link.Mac == wifi.Now.Mac && wifi.Waited == 600 && link.IsOwned());
                return Task.CompletedTask;
            });
            That(wifi.Activations == 1 && wifi.Disposals == 1 && wifi.Now == Previous);
        });
        Case("Address / unknown association is never accepted and sustained detachment is distinct", async () =>
        {
            var wifi = new TestStation { Addresses = [] };
            wifi.OnAuthorize = _ => { wifi.Now = Empty; return Task.CompletedTask; };
            await Refused(wifi, Fixed, Fault.WifiDetached);
            That(wifi.Now == Previous && wifi.Actions.SequenceEqual(new[] { "join", "rejoin" }));
            wifi = new TestStation { Addresses = [] };
            wifi.OnAuthorize = _ =>
            {
                int left = 9;
                wifi.ReadStation = () => left-- > 0 ? Active with { Bssid = "" } : wifi.Now;
                return Task.CompletedTask;
            };
            await Refused(wifi, Fixed, Fault.WifiUnconfirmed);
            That(wifi.Now == Previous);
        });
        Case("Address / allow macOS route installation to settle and reject a VPN takeover", async () =>
        {
            var wifi = new TestStation { Addresses = [] };
            wifi.OwnerPath = () => wifi.Waited < 400 ? null : new("en0", null);
            await Use(wifi, Fixed, link =>
            {
                That(wifi.Waited == 400 && link.ControlAddress.Equals(Client));
                return Task.CompletedTask;
            });
            That(wifi.Activations == 1 && wifi.Now == Previous);
            wifi = new TestStation { Addresses = [Dynamic], Source = Dynamic };
            wifi.OnJoin = () => wifi.Detour = Sample.OwnerIp;
            await Refused(wifi, Sample, Fault.AddressConflict);
        });
        Case("Address / early approval is single-use and released unused if DHCP succeeds", async () =>
        {
            foreach (bool haveLease in new[] { false, true })
            {
                var wifi = new TestStation { Addresses = haveLease ? [Client] : [] };
                var log = new Observer();
                await using (var ahead = await wifi.RequestChangeAsync("en0", null, default))
                {
                    That(wifi.Now == Previous && wifi.Actions.Count == 0 && wifi.Activations == 0);
                    await Use(wifi, Fixed, _ => Task.CompletedTask, log, ahead);
                }
                That(wifi.Now == Previous && wifi.ApplyCount == 1 && wifi.Disposals == 1);
                That(wifi.Activations == (haveLease ? 0 : 1) && wifi.Addresses.Count == (haveLease ? 1 : 0));
                That(!log.Events.Any(e => e.Phase == Phase.AuthorizeAddress));
                That(log.Events.Any(e => e.Address is { Preauthorized: true, Source: not null }));
            }
        });
        Case("Address / transient identifiers after early approval are rechecked before contacting the phone", async () =>
        {
            var wifi = new TestStation();
            int reads = 0;
            wifi.ReadStation = () => ++reads switch
            {
                1 => Previous with { Bssid = "" },
                2 => throw new ShareException(Fault.WifiIdentity),
                3 => Empty,
                _ => Previous
            };
            await new StationManager(wifi, new(new MemoryVault())).ConfirmOriginalAsync(Previous, default);
            That(reads == 4 && wifi.Actions.Count == 0);
        });
        Case("Address / a network switch during Bluetooth setup stops before sending the old client address", async () =>
        {
            foreach (bool early in new[] { true, false })
            {
                var vault = new MemoryVault();
                var registry = new Registry(vault);
                using var paired = Fixture.Pair();
                registry.SaveProfile(paired);
                var saved = vault.Data[Slot.Profile].ToArray();
                var radio = new ScriptRadio();
                var wifi = new TestStation { ReadStation = () => radio.Open.Count > 0 ? Other : Previous };
                var client = new MobileClient(registry, radio, new PairedProtocol(), wifi, new(new SyntheticInternet()), 501);
                var error = await RejectAsync<ShareException>(() => client.ConnectAsync(false, new Observer(), default, early));
                That(error.Fault == Fault.WrongNetwork && radio.Open.Single() is { Disposed: true, Written.Count: 0 });
                That(wifi.Actions.Count == 0 && wifi.Activations == 0 && wifi.Disposals == (early ? 1 : 0));
                That(vault.Data.Count == 1 && vault.Data[Slot.Profile].SequenceEqual(saved));
            }
        });
        Case("Address / refused early grant, AP switch and automatic attempt never open Bluetooth", async () =>
        {
            foreach (var fault in new[] { Fault.AdminDenied, Fault.WrongNetwork, Fault.AutomaticSuspended, Fault.OtherRoute })
            {
                var vault = new MemoryVault();
                var registry = new Registry(vault);
                using var paired = Fixture.Pair();
                registry.SaveProfile(paired with { Automatic = true });
                var saved = vault.Data[Slot.Profile].ToArray();
                var wifi = new TestStation { RejectAdmin = fault == Fault.AdminDenied };
                var radio = new ScriptRadio();
                var client = new MobileClient(registry, radio, new PairedProtocol(), wifi, new(new SyntheticInternet()), 501);
                wifi.OnAuthorize = _ =>
                {
                    if (fault == Fault.WrongNetwork)
                        wifi.Now = Other;
                    if (fault == Fault.OtherRoute)
                        wifi.Route = new("utun1", null);
                    return Task.CompletedTask;
                };
                var error = await RejectAsync<ShareException>(() => client.ConnectAsync(fault == Fault.AutomaticSuspended,
                    new Observer(), default, authorizeAhead: true));
                That(error.Fault == fault && radio.Open.Count == 0 && wifi.Activations == 0 && wifi.Actions.Count == 0);
                That(wifi.ApplyCount == (fault == Fault.AutomaticSuspended ? 0 : 1));
                That(wifi.Disposals == (fault is Fault.WrongNetwork or Fault.OtherRoute ? 1 : 0));
                That(vault.Data.Count == 1 && vault.Data[Slot.Profile].SequenceEqual(saved));
            }
        });
        Case("Address / a Bluetooth initial request always requires a manual connection", async () =>
        {
            var registry = new Registry(new MemoryVault());
            using var paired = Fixture.Pair();
            registry.SaveProfile(paired with { Automatic = true });
            var wifi = new TestStation();
            var radio = new ScriptRadio();
            var client = new MobileClient(registry, radio, new PairedProtocol(), wifi, new(new SyntheticInternet()), 501);
            var error = await RejectAsync<ShareException>(() => client.ConnectAsync(true, new Observer(), default,
                bluetoothStart: true));
            That(error.Fault == Fault.AutomaticSuspended && radio.Open.Count == 0 && wifi.Actions.Count == 0 &&
                wifi.ApplyCount == 0 && wifi.Activations == 0);
        });
        Case("Address / transient phone path errors retry only the unopened socket", async () =>
        {
            var wifi = new TestStation();
            var log = new Observer();
            var sockets = new List<Socket>();
            await Use(wifi, Sample, async link =>
            {
                using var client = await link.OpenControlAsync(log, default, (tcp, _) =>
                {
                    That(sockets.All(s => s.SafeHandle.IsClosed && s != tcp.Client));
                    sockets.Add(tcp.Client);
                    if (sockets.Count < 3)
                        throw new SocketException((int)(sockets.Count == 1 ? SocketError.HostUnreachable : SocketError.NetworkUnreachable));
                    return Task.CompletedTask;
                });
                That(sockets.Count == 3 && sockets.Last() == client.Client && !client.Client.SafeHandle.IsClosed);
            });
            That(wifi.Now == Previous && wifi.Waited == 650 && wifi.ApplyCount == 0 && sockets.All(s => s.SafeHandle.IsClosed));
            That(log.Events.Select(e => e.Route?.State).SequenceEqual(new RouteState?[]
                { RouteState.HostUnreachable, RouteState.NetworkUnreachable }));
        });
        Case("Address / path failures have a bounded budget, denied and refused sockets never retry", async () =>
        {
            foreach (var code in new[] { SocketError.AccessDenied, SocketError.ConnectionRefused,
                SocketError.HostUnreachable, SocketError.NetworkUnreachable })
            {
                var wifi = new TestStation();
                int count = 0;
                var failure = await RejectAsync<ShareException>(() => Use(wifi, Sample, link =>
                    link.OpenControlAsync(new Observer(), default, (_, _) =>
                    {
                        count++;
                        throw new SocketException((int)code);
                    })));
                RouteState? state = code switch
                {
                    SocketError.HostUnreachable => RouteState.HostUnreachable,
                    SocketError.NetworkUnreachable => RouteState.NetworkUnreachable,
                    _ => null
                };
                That(failure.Fault == (code == SocketError.AccessDenied ? Fault.LocalNetwork : Fault.TcpUnreachable));
                That(failure.Route == (state == null ? null : new RouteDetails(RouteTarget.Phone, state.Value)));
                That(count == (state == null ? 1 : 4) && wifi.Waited == (state == null ? 0 : 1500));
                That(wifi.Now == Previous && wifi.ApplyCount == 0);
            }
        });
        Case("Address / cancellation and network changes stop a pending phone path retry", async () =>
        {
            foreach (var expected in new Fault?[] { null, Fault.NetworkChanged, Fault.AddressLost, Fault.AddressConflict, Fault.RouteMissing })
            {
                using var cancel = new CancellationTokenSource();
                var wifi = new TestStation();
                int count = 0;
                wifi.OnWait = () =>
                {
                    switch (expected)
                    {
                        case null: cancel.Cancel(); break;
                        case Fault.NetworkChanged: wifi.Now = Other; break;
                        case Fault.AddressLost: wifi.Addresses.Clear(); break;
                        case Fault.AddressConflict: wifi.Detour = Sample.OwnerIp; break;
                        case Fault.RouteMissing: wifi.OwnerPath = () => null; break;
                    }
                };
                Task Connect() => Use(wifi, Sample, link => link.OpenControlAsync(new Observer(), cancel.Token, (_, _) =>
                {
                    count++;
                    throw new SocketException((int)SocketError.HostUnreachable);
                }), token: cancel.Token);
                if (expected == null) await RejectAsync<OperationCanceledException>(Connect);
                else That((await RejectAsync<ShareException>(Connect)).Fault == expected);
                That(wifi.Now == (expected == Fault.NetworkChanged ? Other : Previous) && count == 1 && wifi.ApplyCount == 0);
            }
        });
        Case("Address / a late system gateway or DNS is not overwritten or removed", async () =>
        {
            foreach (bool gateway in new[] { true, false })
            {
                var wifi = new TestStation();
                var servers = new[] { Resolver, IPAddress.Parse("1.1.1.1") };
                if (gateway)
                    wifi.Route = null;
                else
                    wifi.Servers = [];
                wifi.OnAuthorize = _ =>
                {
                    if (gateway)
                        wifi.Route = new(Active.Name, Sample.OwnerIp);
                    else
                        wifi.Servers = servers;
                    return Task.CompletedTask;
                };
                await Use(wifi, Sample, async link =>
                {
                    await link.SelectSourceAsync(default);
                    await link.ConfigureAsync(new Modem().Reply, default);
                });
                That(wifi.Activations == 0 && wifi.ApplyCount == 1 && wifi.Disposals == 1);
                That(wifi.Route?.Matches(Active.Name, Sample.OwnerIp) == true && wifi.Servers.Contains(Resolver));
            }
        });
        Case("Address / user cancellation between approval and commit prevents an alias", async () =>
        {
            var wifi = new TestStation { Addresses = [] };
            using var cts = new CancellationTokenSource();
            wifi.OnAuthorize = _ => { cts.Cancel(); return Task.CompletedTask; };
            await RejectAsync<OperationCanceledException>(() => Use(wifi, Fixed, Never, token: cts.Token));
            That(wifi.Now == Previous && wifi.Disposals == 1 && wifi.Activations == 0);
        });
    }
}
