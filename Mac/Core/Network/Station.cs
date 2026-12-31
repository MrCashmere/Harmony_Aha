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
    bool Alive { get; }
    // Authorization alone cannot change network state. Activate at most once
    // after rechecking the target. False means macOS won an address race.
    Task<bool> ActivateAsync(Change change, CancellationToken token);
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
    // A null plan allows a single temporary private IPv4 alias on this
    // interface only. Gateway and DNS always require their own exact plan.
    Task<IAdjustment> RequestChangeAsync(string name, Change? plan, CancellationToken token);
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
    // CoreWLAN may redact one or more identifiers while the system sheet
    // dismisses. Wait for a complete observation, never infer ownership.
    private async Task<Station> ReadAssociationAsync(CancellationToken token)
    {
        for (int i = 0; ; i++)
        {
            if (i > 0)
                await platform.WaitAsync(150, token);
            token.ThrowIfCancellationRequested();
            try
            {
                var now = platform.Snapshot();
                now.Validate();
                return now;
            }
            catch (ShareException ex) when (i < 8 && ex.Fault is Fault.WifiIdentity or Fault.Location) { }
        }
    }
    internal async Task ConfirmOriginalAsync(Station original, CancellationToken token)
    {
        var current = await ReadAssociationAsync(token);
        for (int i = 0; original.Associated && !current.Associated && i < 5; i++)
        {
            await platform.WaitAsync(150, token);
            current = await ReadAssociationAsync(token);
        }
        if (!current.Unchanged(original))
            throw new ShareException(Fault.WrongNetwork);
        await CheckRoutesAsync(original.Name, token);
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
        var now = await ReadAssociationAsync(token);
        if (now.Name != record.Iface || !now.Powered)
            throw new ShareException(Fault.Restore);
        if (now.Is(record.Iface, record.Target, record.Bssid))
        {
            platform.Leave(record);
            for (int i = 0; i < 24 && now.Is(record.Iface, record.Target, record.Bssid); i++)
            {
                await platform.WaitAsync(200, token);
                now = await ReadAssociationAsync(token);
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
            for (int i = 0; i < 32 && !(now = await ReadAssociationAsync(token)).Associated; i++)
                await platform.WaitAsync(250, token);
            if (!now.Associated || now.Name != record.Iface || now.Is(record.Iface, record.Target, record.Bssid))
                throw new ShareException(Fault.Restore);
        }
        registry.Restored();
    }
    private async Task<Station> JoinedAsync(Station original, Offer offer, CancellationToken token)
    {
        for (int i = 0; i <= 24; i++)
        {
            if (i != 0)
                await platform.WaitAsync(200, token);
            token.ThrowIfCancellationRequested();
            Station now;
            try { now = platform.Snapshot(); }
            catch (ShareException ex) when (ex.Fault == Fault.WifiIdentity && i < 24) { continue; }
            if (!now.Powered)
                throw new ShareException(Fault.WifiOff);
            if (now.Name != original.Name || now.Index != original.Index)
                throw new ShareException(Fault.NetworkChanged);
            if (now.Is(original.Name, offer.Ssid, offer.Bssid))
            {
                if (now.Frequency == offer.Frequency && WifiFacts.ValidMac(now.Mac))
                    return now;
                if (now.Frequency != 0 && now.Frequency != offer.Frequency)
                    throw new ShareException(Fault.NetworkMismatch);
            }
            else if (now.Associated && WifiFacts.ValidSsid(now.Ssid) && WifiFacts.ValidMac(now.Bssid) &&
                !now.Is(original.Name, original.Ssid, original.Bssid))
                throw new ShareException(Fault.NetworkMismatch);
        }
        throw new ShareException(Fault.WifiUnconfirmed);
    }
    internal async Task UseAsync(Station original, Offer offer, bool automatic, IFeedback feedback,
        Func<StationLink, CancellationToken, Task> action, CancellationToken token, IAdjustment? earlyAddress = null)
    {
        token.ThrowIfCancellationRequested();
        if (automatic && earlyAddress != null)
            throw new ShareException(Fault.AutomaticSuspended);
        original.Validate();
        await CheckRoutesAsync(original.Name, token);
        if (platform.SubnetInUseElsewhere(original.Name, offer.OwnerIp) ||
            await platform.RouteAsync(offer.OwnerIp, token) is { } path && path.Interface != original.Name)
            throw new ShareException(Fault.AddressConflict);
        token.ThrowIfCancellationRequested();
        if (!(await ReadAssociationAsync(token)).Unchanged(original) || original.Is(original.Name, offer.Ssid, offer.Bssid))
            throw new ShareException(Fault.WrongNetwork);
        if (registry.ReadRecovery() != null)
            throw new ShareException(Fault.Restore);
        var record = new StationRecovery(original.Name, original.Ssid, original.Bssid, offer.Ssid, offer.Bssid);
        var previousAddresses = platform.Assigned(original.Name).ToArray();
        registry.SaveRecovery(record);
        bool clean = true;
        try
        {
            feedback.Report(new(Phase.Joining));
            await platform.AssociateAsync(original, offer, token);
            var station = await JoinedAsync(original, offer, token);
            var link = new StationLink(platform, station, offer, automatic);
            try
            {
                await link.PrepareAsync(previousAddresses, earlyAddress, feedback, token);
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
    private IPAddress? control;
    internal IPAddress ControlAddress => control ?? throw new ShareException(Fault.AddressSetup);
    // Synchronous transport lease validation must fail closed. Never block
    // its I/O thread or reuse an old observation for a new operation.
    internal bool IsOwned()
    {
        try { return platform.Snapshot().Unchanged(station); }
        catch { return false; }
    }
    internal async Task RequireOwnedAsync(CancellationToken token)
    {
        // CoreWLAN can return incomplete snapshots during a switch or an
        // authorization sheet. A missing identifier is never permission to
        // write. A confirmed change of interface or AP stops immediately.
        Fault unavailable = Fault.WifiUnconfirmed;
        string? newMac = null;
        for (int i = 0; i <= 8; i++)
        {
            if (i > 0)
                await platform.WaitAsync(150, token);
            token.ThrowIfCancellationRequested();
            Station now;
            try { now = platform.Snapshot(); }
            catch (ShareException ex) when (ex.Fault == Fault.WifiIdentity) { continue; }
            if (!now.Powered)
                throw new ShareException(Fault.WifiOff);
            if (now.Name != Name || now.Index != station.Index ||
                WifiFacts.ValidSsid(now.Ssid) && now.Ssid != offer.Ssid ||
                WifiFacts.ValidMac(now.Bssid) && !WifiFacts.Same(now.Bssid, offer.Bssid))
                throw new ShareException(Fault.NetworkChanged);
            unavailable = now.Associated ? Fault.WifiUnconfirmed : Fault.WifiDetached;
            if (!now.Is(Name, offer.Ssid, offer.Bssid) || !WifiFacts.ValidMac(now.Mac))
                continue;
            if (now.Unchanged(station))
                return;
            // The per-network private MAC may settle after association. Only
            // adopt it before opening TCP, on two matching target snapshots.
            if (control != null)
                throw new ShareException(Fault.WifiIdentity);
            if (now.Frequency == offer.Frequency && newMac == now.Mac)
            {
                station = now;
                return;
            }
            newMac = now.Mac;
        }
        throw new ShareException(unavailable);
    }
    private bool Contains(IPAddress address) => platform.Assigned(Name).Contains(address);
    internal Traffic Counters() => platform.Counters(Name);
    private async Task ApplyAsync(Adjustment kind, CancellationToken token, IPAddress[]? dns = null)
    {
        await RequireOwnedAsync(token);
        if (automatic)
            throw new ShareException(Fault.AutomaticSuspended);
        var change = new Change(kind, Name, ControlAddress, offer.OwnerIp, dns ?? []);
        var lease = await platform.RequestChangeAsync(Name, change, token);
        bool applied = false;
        try
        {
            // A dialog may have been open for a long time. Recheck after
            // approval, including DHCP installing a route or DNS in the gap.
            await RequireOwnedAsync(token);
            if (DataSource == null || !Contains(DataSource) || !Contains(ControlAddress))
                throw new ShareException(Fault.AddressLost);
            if (kind == Adjustment.Dns)
            {
                await ConfirmPathAsync(Sentinel, token);
                if (change.Dns.All((await platform.DnsAsync(token)).Contains))
                    return;
                foreach (var server in change.Dns)
                    await ConfirmPathAsync(server, token);
            }
            else
            {
                var current = await platform.RouteAsync(null, token);
                var egress = await platform.RouteAsync(Sentinel, token);
                if (current?.Matches(Name, offer.OwnerIp) == true && egress?.Matches(Name, offer.OwnerIp) == true)
                    return;
                if (current != null || egress != null || !await DirectPathAsync(token))
                    throw new ShareException(Fault.OtherRoute);
            }
            await RequireOwnedAsync(token);
            applied = await lease.ActivateAsync(change, token);
            if (!applied)
                throw new ShareException(kind == Adjustment.Dns ? Fault.Dns : Fault.RouteSetup);
            lock (leases)
                leases.Add(lease);
            await RequireOwnedAsync(token);
        }
        finally
        {
            if (!applied)
                await lease.DisposeAsync();
        }
    }
    private async Task<IPAddress?> FindAddressAsync(IPAddress[] previous, CancellationToken token)
    {
        await RequireOwnedAsync(token);
        var assigned = platform.Assigned(Name);
        if (assigned.Contains(offer.OwnerIp) || platform.SubnetInUseElsewhere(Name, offer.OwnerIp))
            throw new ShareException(Fault.AddressConflict);
        if (offer.ClientIp != null && assigned.Contains(offer.ClientIp))
            return offer.ClientIp;
        if (!offer.Dhcp)
            return null;
        // Sockets must use the real DHCP allocation, never a guessed host.
        // Do not reuse an address left over from the previous association.
        var source = platform.SourceTo(offer.OwnerIp);
        return source != null && WifiFacts.SameSubnet(source, offer.OwnerIp) &&
            !previous.Contains(source) && assigned.Contains(source) ? source : null;
    }
    private async Task<bool> DirectPathAsync(CancellationToken token)
    {
        var path = await platform.RouteAsync(offer.OwnerIp, token);
        if (path == null)
            return false;
        if (path.Interface != Name)
            throw new ShareException(Fault.AddressConflict);
        return path.Gateway == null || path.Gateway.Equals(offer.OwnerIp);
    }
    internal async Task PrepareAsync(IPAddress[] previous, IAdjustment? early, IFeedback feedback, CancellationToken token)
    {
        long start = Environment.TickCount64;
        void Report(Phase phase, AddressSource? source = null) =>
            feedback.Report(new(phase, Address: new(offer.Dhcp, offer.ClientIp != null, early != null,
                Environment.TickCount64 - start, source)));
        Report(Phase.Addressing);
        var address = await FindAddressAsync(previous, token);
        if (address == null && offer.Dhcp)
        {
            Report(Phase.WaitingAddress);
            // Spend at most 1.8 s waiting for DHCP if a static fallback exists.
            // The phone can end the entire handshake while a prompt is open.
            int checks = offer.ClientIp == null || automatic ? 35 : 12;
            for (int i = 0; i < checks && address == null; i++)
            {
                await platform.WaitAsync(150, token);
                address = await FindAddressAsync(previous, token);
            }
        }
        bool temporary = false;
        if (address == null)
        {
            if (offer.ClientIp == null)
                throw new ShareException(Fault.DhcpTimeout);
            if (automatic)
                throw new ShareException(Fault.AutomaticSuspended);
            var change = new Change(Adjustment.Address, Name, offer.ClientIp, offer.OwnerIp, []);
            await DirectPathAsync(token); // refuse a conflicting route before prompting
            if (early == null)
                Report(Phase.AuthorizeAddress);
            var lease = early ?? await platform.RequestChangeAsync(Name, change, token);
            lock (leases)
                leases.Add(lease);
            // DHCP can finish, or the AP can disappear, during authorization.
            await DirectPathAsync(token);
            address = await FindAddressAsync(previous, token);
            if (address == null)
            {
                Report(Phase.ApplyAddress);
                temporary = await lease.ActivateAsync(change, token);
                address = offer.ClientIp;
            }
            if (!temporary)
            {
                lock (leases)
                    leases.Remove(lease);
                await lease.DisposeAsync();
            }
        }
        else if (early != null)
            await early.DisposeAsync();
        Report(Phase.ConfirmAddress, temporary ? AddressSource.Temporary :
            address.Equals(offer.ClientIp) ? AddressSource.Proposed : AddressSource.Dhcp);
        // ifconfig and the kernel routing table need not update atomically.
        for (int i = 0; i <= 12; i++)
        {
            if (i > 0)
                await platform.WaitAsync(100, token);
            await RequireOwnedAsync(token);
            if (Contains(offer.OwnerIp) || platform.SubnetInUseElsewhere(Name, offer.OwnerIp))
                throw new ShareException(Fault.AddressConflict);
            if (Contains(address) && await DirectPathAsync(token))
            {
                await RequireOwnedAsync(token);
                control = address;
                return;
            }
        }
        throw new ShareException(Fault.AddressSetup);
    }
    internal async Task<AssignedSharingSource> SelectSourceAsync(CancellationToken token)
    {
        await RequireOwnedAsync(token);
        var route = await platform.RouteAsync(null, token);
        var egress = await platform.RouteAsync(Sentinel, token);
        if (route != null && !route.Matches(Name, offer.OwnerIp) || egress != null && !egress.Matches(Name, offer.OwnerIp))
            throw new ShareException(Fault.OtherRoute);
        var source = platform.SourceTo(egress == null ? offer.OwnerIp : Sentinel);
        if (source == null || !WifiFacts.SameSubnet(source, offer.OwnerIp) || source.Equals(offer.OwnerIp) || !Contains(source))
            throw new ShareException(Fault.AddressConflict);
        await RequireOwnedAsync(token);
        DataSource = source;
        return new(Name, source, station.Index);
    }
    internal async Task ConfigureAsync(DataCallSetup.Response config, CancellationToken token)
    {
        await RequireOwnedAsync(token);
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
        await RequireOwnedAsync(token);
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
                await RequireOwnedAsync(token);
                lock (leases)
                {
                    if (leases.Any(lease => !lease.Alive))
                        throw new ShareException(Fault.HelperExited);
                }
                if (!Contains(ControlAddress))
                    throw new ShareException(Fault.AddressLost);
                if (DataSource != null && !Contains(DataSource))
                    throw new ShareException(Fault.AddressLost);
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
