using System.Net.Sockets;
using static GroupTests;

internal sealed class TestStation : IStationPlatform
{
    internal static readonly Station Previous = new("en0", 4, Local, true, true, "Home WiFi", "02:04:05:aa:bb:cc", 2412);
    internal static readonly Station Empty = Previous with { Ssid = "", Bssid = "", Associated = false, Frequency = 0 };
    internal static readonly Station Active = Previous with { Ssid = Sample.Ssid, Bssid = Sample.Bssid, Frequency = Sample.Frequency, Mac = "02:22:33:44:55:66" };
    internal static readonly Station Other = Previous with { Ssid = "New WiFi", Bssid = "02:22:33:aa:bb:cc" };
    internal static readonly IPAddress Resolver = IPAddress.Parse("223.5.5.5");
    internal Station Now = Previous;
    internal Station Joined = Active;
    internal List<IPAddress> Addresses = [Client];
    internal IPAddress[] Servers = [Resolver];
    internal IPAddress? Source = Client;
    internal PathInfo? Route = new("en0", Sample.OwnerIp);
    internal IPAddress? Detour;
    internal List<string> Actions = [];
    internal bool RefuseJoin, FailRejoin, RejectAdmin, FailUndo, Conflict, HelperExited;
    internal Action? OnJoin, OnWait, OnActivate;
    internal Func<CancellationToken, Task>? OnAuthorize;
    internal Func<Station>? ReadStation;
    internal Func<PathInfo?>? OwnerPath;
    internal Func<PathInfo?>? DefaultPath;
    internal Action<RouteTarget>? OnLookup;
    internal Func<IPAddress?, RouteTarget, CommandResult>? RouteCommand;
    internal int Waited, Activations, Disposals;
    internal IPAddress[] PreviousAddresses = [];
    internal int ApplyCount;
    internal Traffic Totals = new(5678, 1234);
    public Task AuthorizeAsync(bool prompt, CancellationToken token) => Task.CompletedTask;
    public Station Snapshot() => ReadStation?.Invoke() ?? Now;
    public Task AssociateAsync(Station original, Offer offer, CancellationToken token)
    {
        That(original == Now && offer == Sample with
        {
            AuthPort = offer.AuthPort, Dhcp = offer.Dhcp, ClientIp = offer.ClientIp
        });
        Actions.Add("join");
        OnJoin?.Invoke();
        if (RefuseJoin)
        {
            Now = Empty;
            throw new ShareException(Fault.Associate);
        }
        Now = Joined;
        return Task.CompletedTask;
    }
    public void Leave(StationRecovery record)
    {
        That(Now.Is(Active.Name, Active.Ssid, Active.Bssid));
        Actions.Add("leave");
        Now = Empty;
    }
    public Task RejoinAsync(StationRecovery record, CancellationToken token)
    {
        That(!Now.Associated && record.Original == Previous.Ssid);
        Actions.Add("rejoin");
        if (!FailRejoin)
            Now = Previous;
        return Task.CompletedTask;
    }
    public bool SubnetInUseElsewhere(string name, IPAddress target) => Conflict;
    public IReadOnlyList<IPAddress> Assigned(string name) => Now.Is(Active.Name, Active.Ssid, Active.Bssid) ? Addresses : PreviousAddresses;
    internal Func<IPAddress, IPAddress?>? SelectSource;
    internal IPAddress? Primary;
    public Task<IPAddress?> PrimaryAddressAsync(string name, CancellationToken token)
    {
        That(name == Now.Name);
        return Task.FromResult(Primary);
    }
    public IPAddress? SourceTo(IPAddress ip) => SelectSource != null ? SelectSource(ip) :
        ip.Equals(Sample.OwnerIp) || Route != null ? Source : null;
    public Task<PathInfo?> RouteAsync(IPAddress? ip, CancellationToken token, RouteTarget target)
    {
        OnLookup?.Invoke(target);
        if (ip == null && DefaultPath != null)
            return Task.FromResult(DefaultPath());
        if (RouteCommand != null)
            return MacRoute.ResolveAsync(target, _ => Task.FromResult(RouteCommand(ip, target)), token);
        if (ip?.Equals(Sample.OwnerIp) == true && OwnerPath != null)
            return Task.FromResult(OwnerPath());
        if (ip != null && ip.Equals(Detour))
            return Task.FromResult<PathInfo?>(new("utun3", null));
        return Task.FromResult(ip?.Equals(Sample.OwnerIp) == true ? new PathInfo("en0", null) : Route);
    }
    public Task<IReadOnlyList<IPAddress>> DnsAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<IPAddress>>(Servers);
    public Task WaitAsync(int milliseconds, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Now.Is(Active.Name, Active.Ssid, Active.Bssid))
        {
            Waited += milliseconds;
            OnWait?.Invoke();
        }
        return Task.CompletedTask;
    }
    public Traffic Counters(string name) => Totals;
    private sealed class Revert(TestStation wifi, string name, Change? plan) : IAdjustment
    {
        private bool disposed, started;
        private Action? release;
        public bool Alive => !disposed && !wifi.HelperExited;
        public Task<bool> ActivateAsync(Change change, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            That(Alive && !started && wifi.Now.Is(name, Active.Ssid, Active.Bssid));
            That(plan == null ? change.Kind == Adjustment.Address && change.Dns.Length == 0 : plan == change);
            started = true;
            wifi.Activations++;
            wifi.OnActivate?.Invoke();
            if (change.Kind == Adjustment.Address && wifi.Addresses.Contains(change.Address) ||
                change.Kind == Adjustment.Gateway && wifi.Route != null)
                return Task.FromResult(false);
            release = wifi.Apply(change);
            return Task.FromResult(true);
        }
        public ValueTask DisposeAsync()
        {
            if (!disposed)
            {
                disposed = true;
                wifi.Disposals++;
                release?.Invoke();
            }
            return ValueTask.CompletedTask;
        }
    }
    public async Task<IAdjustment> RequestChangeAsync(string name, Change? plan, CancellationToken token)
    {
        That(name == Now.Name);
        ApplyCount++;
        if (OnAuthorize != null)
            await OnAuthorize(token);
        if (RejectAdmin)
            throw new ShareException(Fault.AdminDenied);
        return new Revert(this, name, plan);
    }
    private Action Apply(Change change)
    {
        Actions.Add("add " + change.Kind);
        var prior = Servers;
        switch (change.Kind)
        {
            case Adjustment.Address:
                That(!Addresses.Contains(change.Address));
                Addresses.Add(change.Address);
                break;
            case Adjustment.Gateway:
                That(Route == null);
                Route = new(Now.Name, change.Gateway);
                break;
            case Adjustment.Dns:
                That(change.Dns.Except(Servers).Any());
                Servers = change.Dns;
                break;
        }
        return () =>
        {
            Actions.Add("remove " + change.Kind);
            switch (change.Kind)
            {
                case Adjustment.Address:
                    Addresses.Remove(change.Address);
                    break;
                case Adjustment.Gateway:
                    Route = null;
                    break;
                case Adjustment.Dns:
                    Servers = prior;
                    break;
            }
            if (FailUndo)
                throw new IOException();
        };
    }
}
internal sealed class Modem : ISharedNetworkControl
{
    internal DataCallSetup.Response Reply = new(0, 0, 0, 1, 2, "IP", "data", "10.80.1.5/24", "223.5.5.5 1.1.1.1", "", "", 0, 0, 11);
    internal int Result;
    internal AssignedSharingSource? Source;
    public DataCallSetup.Response? Configuration => Reply;
    public Task<DataCallSetup.Response> WaitForConfigurationAsync(CancellationToken token) => Task.FromResult(Reply);
    public Task<PeerRouteConfiguration.Reply> ConfigurePeerRouteAsync(AssignedSharingSource source, CancellationToken token)
    {
        Source = source;
        return Task.FromResult(new PeerRouteConfiguration.Reply(1, Result));
    }
}
internal sealed class SyntheticInternet : IInternetTransport
{
    internal int DnsCalls, TlsCalls;
    internal IPAddress? ObservedSource, OnlyResolver;
    internal bool DnsFail, SameAnswer, PrivateAnswer, TlsFail, OneSiteOnly, SystemDnsFail;
    internal Action? AfterTls;
    internal readonly HashSet<string> Sites = [];
    public Task<IPAddress[]> LookupAsync(string host, IPAddress resolver, IPAddress source, CancellationToken token,
        LinkTrace? trace = null) => SystemDnsFail ? throw new SocketException() : QueryAsync(host, resolver, source, token);
    public Task<IPAddress[]> QueryAsync(string host, IPAddress resolver, IPAddress source, CancellationToken token)
    {
        DnsCalls++;
        ObservedSource = source;
        if (DnsFail || OnlyResolver != null && !resolver.Equals(OnlyResolver))
            throw new SocketException();
        return Task.FromResult(new[] { IPAddress.Parse(PrivateAnswer ? "192.168.0.2" : SameAnswer ? "8.8.8.8" : "8.8.8." + DnsCalls) });
    }
    public Task<bool> HttpsAsync(string host, IPAddress remote, IPAddress source, CancellationToken token)
    {
        TlsCalls++;
        Sites.Add(host);
        AfterTls?.Invoke();
        return Task.FromResult(!TlsFail && (!OneSiteOnly || TlsCalls == 1));
    }
}
