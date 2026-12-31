using System.Net;
using HwCommShare.Independent;

namespace CommShare.Mac;

internal sealed record Station(string Name, int Index, string Mac, bool Powered, bool Associated, string Ssid, string Bssid, int Frequency)
{
    public override string ToString() => nameof(Station);
    internal bool Is(string name, string ssid, string bssid) => Powered && Associated && Name == name &&
        Ssid == ssid && WifiFacts.Same(Bssid, bssid);
    internal bool Unchanged(Station before) => Name == before.Name && Index == before.Index && Powered &&
        WifiFacts.Same(Mac, before.Mac) && Associated == before.Associated &&
        (!Associated || Is(before.Name, before.Ssid, before.Bssid));
    internal void Validate()
    {
        if (!Powered)
            throw new ShareException(Fault.WifiOff);
        if (!WifiFacts.ValidInterface(Name) || Index <= 0 || !WifiFacts.ValidMac(Mac))
            throw new ShareException(Fault.WifiIdentity);
        if (Associated && (!WifiFacts.ValidSsid(Ssid) || !WifiFacts.ValidMac(Bssid)))
            throw new ShareException(Fault.Location);
    }
}
internal sealed record PathInfo(string Interface, IPAddress? Gateway)
{
    internal bool Matches(string name, IPAddress owner) => Interface == name && owner.Equals(Gateway);
}
internal enum Adjustment
{
    Address, Gateway, Dns
}
internal sealed record Change(Adjustment Kind, string Name, IPAddress Address, IPAddress Gateway, IPAddress[] Dns)
{
    public override string ToString() => Kind.ToString();
}
internal interface IAdjustment : IAsyncDisposable
{
    bool Alive
    {
        get;
    }
}
internal interface IStationPlatform
{
    Task AuthorizeAsync(bool prompt, CancellationToken token);
    Station Snapshot();
    Task AssociateAsync(Station original, Offer offer, CancellationToken token);
    void Leave(StationRecovery record);
    Task RejoinAsync(StationRecovery record, CancellationToken token);
    IReadOnlyList<IPAddress> Assigned(string name);
    bool SubnetInUseElsewhere(string name, IPAddress target);
    IPAddress? SourceTo(IPAddress destination);
    Task<PathInfo?> RouteAsync(IPAddress? destination, CancellationToken token);
    Task<IReadOnlyList<IPAddress>> DnsAsync(CancellationToken token);
    Task<IAdjustment> ApplyAsync(Change change, Func<bool> ownsLink, CancellationToken token);
    Traffic Counters(string name);
    Task WaitAsync(int milliseconds, CancellationToken token) => Task.Delay(milliseconds, token);
}

internal sealed class StationManager(IStationPlatform platform, Registry registry)
{
    private async Task CheckRoutesAsync(string name, CancellationToken token)
    {
        // A split-tunnel VPN can own public traffic without replacing default.
        foreach (var target in new IPAddress?[] { null, StationLink.Sentinel })
        {
            var route = await platform.RouteAsync(target, token);
            if (route != null && route.Interface != name)
                throw new ShareException(Fault.OtherRoute);
        }
    }
    internal async Task<Station> PrepareAsync(bool automatic, CancellationToken token)
    {
        await platform.AuthorizeAsync(!automatic, token);
        var station = platform.Snapshot();
        station.Validate();
        if (automatic && station.Associated)
            throw new ShareException(Fault.AutomaticSuspended);
        await CheckRoutesAsync(station.Name, token);
        return station;
    }
    internal async Task RecoverAsync(CancellationToken token)
    {
        var existing = registry.ReadRecovery();
        if (existing == null)
            return;
        await platform.AuthorizeAsync(true, token);
        await RestoreAsync(existing, token);
    }
    private async Task RestoreAsync(StationRecovery record, CancellationToken token)
    {
        var now = platform.Snapshot();
        if (now.Name != record.Iface || !now.Powered)
            throw new ShareException(Fault.Restore);
        if (now.Is(record.Iface, record.Target, record.Bssid))
        {
            platform.Leave(record);
            for (int i = 0; i < 24 && now.Is(record.Iface, record.Target, record.Bssid); i++)
            {
                await platform.WaitAsync(200, token);
                now = platform.Snapshot();
            }
            if (now.Is(record.Iface, record.Target, record.Bssid))
                throw new ShareException(Fault.Restore);
        }
        if (now.Associated && (!WifiFacts.ValidSsid(now.Ssid) || !WifiFacts.ValidMac(now.Bssid)))
            throw new ShareException(Fault.Restore);
        // An unrelated association belongs to the user or to macOS Auto-Join.
        // Only rejoin the saved network while the intended radio is still idle.
        if (!now.Associated && record.Original.Length > 0)
        {
            await platform.RejoinAsync(record, token);
            for (int i = 0; i < 32 && !(now = platform.Snapshot()).Associated; i++)
                await platform.WaitAsync(250, token);
            if (!now.Associated || now.Name != record.Iface || now.Is(record.Iface, record.Target, record.Bssid))
                throw new ShareException(Fault.Restore);
        }
        registry.Restored();
    }
    internal async Task UseAsync(Station original, Offer offer, bool automatic, IFeedback feedback,
        Func<StationLink, CancellationToken, Task> action, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        original.Validate();
        await CheckRoutesAsync(original.Name, token);
        if (platform.SubnetInUseElsewhere(original.Name, offer.OwnerIp) ||
            await platform.RouteAsync(offer.OwnerIp, token) is { } path && path.Interface != original.Name)
            throw new ShareException(Fault.AddressConflict);
        token.ThrowIfCancellationRequested();
        if (!platform.Snapshot().Unchanged(original) || original.Is(original.Name, offer.Ssid, offer.Bssid))
            throw new ShareException(Fault.WrongNetwork);
        if (registry.ReadRecovery() != null)
            throw new ShareException(Fault.Restore);
        var record = new StationRecovery(original.Name, original.Ssid, original.Bssid, offer.Ssid, offer.Bssid);
        registry.SaveRecovery(record);
        bool clean = true;
        try
        {
            feedback.Report(new(Phase.Joining));
            await platform.AssociateAsync(original, offer, token);
            var station = platform.Snapshot();
            for (int i = 0; i < 24 && !station.Is(original.Name, offer.Ssid, offer.Bssid); i++)
            {
                if (station.Associated && !station.Unchanged(original))
                    throw new ShareException(Fault.NetworkMismatch);
                await platform.WaitAsync(250, token);
                station = platform.Snapshot();
            }
            if (!station.Is(original.Name, offer.Ssid, offer.Bssid) || station.Frequency != offer.Frequency || station.Index != original.Index)
                throw new ShareException(Fault.NetworkMismatch);
            station.Validate();
            var link = new StationLink(platform, station, offer, automatic);
            try
            {
                feedback.Report(new(Phase.Addressing));
                await link.PrepareAsync(token);
                await link.WatchAsync(action, token);
            }
            finally
            {
                feedback.Report(new(Phase.Restoring));
                clean = await link.ReleaseAsync();
            }
        }
        finally
        {
            feedback.Report(new(Phase.Restoring));
            try
            {
                using var finish = new CancellationTokenSource(TimeSpan.FromSeconds(23));
                await RestoreAsync(record, finish.Token);
            }
            catch (Exception e) { throw new ShareException(Fault.Restore, inner: e); }
            if (!clean)
                throw new ShareException(Fault.Restore);
        }
    }
}

internal sealed class StationLink(IStationPlatform platform, Station station, Offer offer, bool automatic)
{
    internal static readonly IPAddress Sentinel = IPAddress.Parse("1.1.1.1");
    private readonly List<IAdjustment> leases = [];
    internal string Name => station.Name;
    internal string Mac => station.Mac;
    internal Offer Offer => offer;
    private IPAddress[] suggestedDns = [];
    private bool dnsApplied;
    internal IPAddress? DataSource
    {
        get; private set;
    }
    internal bool IsOwned()
    {
        try
        {
            return platform.Snapshot().Unchanged(station);
        }
        catch { return false; }
    }
    private void RequireOwned()
    {
        if (!IsOwned())
            throw new ShareException(Fault.LinkLost);
    }
    private bool Contains(IPAddress address) => platform.Assigned(Name).Contains(address);
    internal Traffic Counters() => platform.Counters(Name);
    private async Task ApplyAsync(Adjustment kind, CancellationToken token, IPAddress[]? dns = null)
    {
        RequireOwned();
        if (automatic)
            throw new ShareException(Fault.AutomaticSuspended);
        var change = new Change(kind, Name, offer.ClientIp, offer.OwnerIp, dns ?? []);
        var lease = await platform.ApplyAsync(change, IsOwned, token);
        lock (leases)
            leases.Add(lease);
        token.ThrowIfCancellationRequested();
        RequireOwned();
    }
    internal async Task PrepareAsync(CancellationToken token)
    {
        RequireOwned();
        // Give DHCP a chance, then add only the negotiated GC alias if needed.
        for (int i = 0; i < 16 && !Contains(offer.ClientIp); i++)
            await platform.WaitAsync(250, token);
        RequireOwned();
        if (Contains(offer.OwnerIp) || platform.SubnetInUseElsewhere(Name, offer.OwnerIp))
            throw new ShareException(Fault.AddressConflict);
        if (!Contains(offer.ClientIp))
        {
            var prior = await platform.RouteAsync(offer.OwnerIp, token);
            if (prior != null && prior.Interface != Name && prior.Gateway == null)
                throw new ShareException(Fault.AddressConflict);
            await ApplyAsync(Adjustment.Address, token);
        }
        var path = await platform.RouteAsync(offer.OwnerIp, token);
        if (!Contains(offer.ClientIp) || path == null || path.Interface != Name || path.Gateway != null && !path.Gateway.Equals(offer.OwnerIp))
            throw new ShareException(Fault.AddressSetup);
    }
    internal async Task<AssignedSharingSource> SelectSourceAsync(CancellationToken token)
    {
        RequireOwned();
        var route = await platform.RouteAsync(null, token);
        var egress = await platform.RouteAsync(Sentinel, token);
        if (route != null && !route.Matches(Name, offer.OwnerIp) || egress != null && !egress.Matches(Name, offer.OwnerIp))
            throw new ShareException(Fault.OtherRoute);
        var source = platform.SourceTo(egress == null ? offer.OwnerIp : Sentinel);
        if (source == null || !WifiFacts.SameSubnet(source, offer.OwnerIp) || source.Equals(offer.OwnerIp) || !Contains(source))
            throw new ShareException(Fault.AddressConflict);
        RequireOwned();
        DataSource = source;
        return new(Name, source, station.Index);
    }
    internal async Task ConfigureAsync(DataCallSetup.Response config, CancellationToken token)
    {
        RequireOwned();
        if (DataSource == null || !config.ConfigurationCandidate)
            throw new ShareException(Fault.MobileConfiguration);
        var route = await platform.RouteAsync(null, token);
        if (route == null)
            await ApplyAsync(Adjustment.Gateway, token);
        else if (!route.Matches(Name, offer.OwnerIp))
            throw new ShareException(Fault.OtherRoute);
        await ConfirmPathAsync(Sentinel, token);
        suggestedDns = config.Dnses.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => IPAddress.TryParse(s, out var a) && a.ToString() == s ? a : null)
            .OfType<IPAddress>().Where(InternetCheck.UsableResolver).Distinct().Take(3).ToArray();
        if ((await platform.DnsAsync(token)).Count == 0)
            await UsePhoneDnsAsync(token);
    }
    internal async Task<bool> CanUsePhoneDnsAsync(CancellationToken token)
    {
        if (automatic || dnsApplied || suggestedDns.Length == 0)
            return false;
        return suggestedDns.Except(await platform.DnsAsync(token)).Any();
    }
    internal async Task UsePhoneDnsAsync(CancellationToken token)
    {
        if (dnsApplied)
            return;
        if (suggestedDns.Length == 0)
            throw new ShareException(Fault.Dns);
        await ConfirmPathAsync(Sentinel, token);
        var servers = await platform.DnsAsync(token);
        if (suggestedDns.All(servers.Contains))
            return;
        foreach (var server in suggestedDns)
            await ConfirmPathAsync(server, token);
        await ApplyAsync(Adjustment.Dns, token, suggestedDns);
        dnsApplied = true;
    }
    internal async Task ConfirmPathAsync(IPAddress target, CancellationToken token)
    {
        RequireOwned();
        var path = await platform.RouteAsync(target, token);
        bool direct = WifiFacts.SameSubnet(target, offer.OwnerIp);
        if (DataSource == null || path == null || path.Interface != Name ||
            !(direct && path.Gateway == null || path.Matches(Name, offer.OwnerIp)) ||
            !DataSource.Equals(platform.SourceTo(target)) || !Contains(DataSource))
            throw new ShareException(Fault.OtherRoute);
    }
    internal async Task<IReadOnlyList<IPAddress>> DnsAsync(CancellationToken token)
    {
        var current = await platform.DnsAsync(token);
        // Prefer the temporary servers only while macOS reports them as active.
        return dnsApplied ? suggestedDns.Intersect(current).Union(current).ToArray() : current;
    }
    internal async Task WatchAsync(Func<StationLink, CancellationToken, Task> action, CancellationToken token)
    {
        using var life = CancellationTokenSource.CreateLinkedTokenSource(token);
        var work = action(this, life.Token);
        try
        {
            while (!work.IsCompleted)
            {
                var tick = Task.Delay(1500, life.Token);
                if (await Task.WhenAny(tick, work) == work)
                    break;
                token.ThrowIfCancellationRequested();
                RequireOwned();
                lock (leases)
                {
                    if (leases.Any(lease => !lease.Alive))
                        throw new ShareException(Fault.LinkLost);
                }
                if (!Contains(offer.ClientIp))
                    throw new ShareException(Fault.LinkLost);
                if (DataSource != null && !Contains(DataSource))
                    throw new ShareException(Fault.LinkLost);
            }
            await work;
        }
        finally
        {
            life.Cancel();
            try
            {
                await work;
            }
            catch { }
        }
    }
    internal async Task<bool> ReleaseAsync()
    {
        bool success = true;
        IAdjustment[] changes;
        lock (leases)
        {
            changes = leases.ToArray();
            leases.Clear();
        }
        foreach (var lease in changes.Reverse())
        {
            try
            {
                await lease.DisposeAsync();
            }
            catch { success = false; }
        }
        return success;
    }
}
