using System.Net;
using System.Net.Sockets;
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
    internal ShareException Conflict(string wifi, RouteTarget target, Fault fault = Fault.OtherRoute)
    {
        var reason = Interface == wifi ? RouteState.OtherGateway :
            Interface.StartsWith("utun", StringComparison.Ordinal) || Interface.StartsWith("tun", StringComparison.Ordinal) ||
            Interface.StartsWith("ppp", StringComparison.Ordinal) ? RouteState.Tunnel : RouteState.OtherInterface;
        return new RouteDetails(target, reason).Failure(fault);
    }
    public override string ToString() => nameof(PathInfo);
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
    // after rechecking the target. False means macOS already supplied it.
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
    Task<IPAddress?> PrimaryAddressAsync(string name, CancellationToken token) => Task.FromResult<IPAddress?>(null);
    Task<PathInfo?> RouteAsync(IPAddress? destination, CancellationToken token, RouteTarget target);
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
            var check = target == null ? RouteTarget.Default : RouteTarget.Internet;
            var route = await platform.RouteAsync(target, token, check);
            if (route != null && route.Interface != name)
                throw route.Conflict(name, check);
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
    private async Task RestoreAsync(StationRecovery record, CancellationToken token, LinkTrace? trace = null)
    {
        var now = await ReadAssociationAsync(token);
        if (now.Name != record.Iface || !now.Powered)
            throw new ShareException(Fault.Restore);
        int originalIndex = now.Index;
        async Task<Station> ReadSameInterfaceAsync()
        {
            var current = await ReadAssociationAsync(token);
            if (current.Name != record.Iface || current.Index != originalIndex)
                throw new ShareException(Fault.Restore);
            return current;
        }
        if (now.Is(record.Iface, record.Target, record.Bssid))
        {
            platform.Leave(record);
            for (int i = 0; i < 24 && now.Is(record.Iface, record.Target, record.Bssid); i++)
            {
                await platform.WaitAsync(200, token);
                now = await ReadSameInterfaceAsync();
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
            for (int i = 0; i <= 32; i++)
            {
                if (i > 0)
                    await platform.WaitAsync(250, token);
                now = await ReadSameInterfaceAsync();
                if (now.Associated)
                    break;
            }
            if (!now.Associated || now.Name != record.Iface || now.Is(record.Iface, record.Target, record.Bssid))
                throw new ShareException(Fault.Restore);
        }
        registry.Restored();
        trace?.Invoke(!now.Associated ? LinkEvent.OriginalIdle :
            now.Ssid == record.Original ? LinkEvent.OriginalRestored : LinkEvent.OtherNetworkPreserved);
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
        if (platform.SubnetInUseElsewhere(original.Name, offer.OwnerIp))
            throw new ShareException(Fault.AddressConflict);
        if (await platform.RouteAsync(offer.OwnerIp, token, RouteTarget.Phone) is { } path && path.Interface != original.Name)
            throw path.Conflict(original.Name, RouteTarget.Phone, Fault.AddressConflict);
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
            var link = new StationLink(platform, station, offer, automatic, original.Mac);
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
                await RestoreAsync(record, finish.Token, feedback.Trace);
            }
            catch (Exception e) { throw new ShareException(Fault.Restore, inner: e); }
            if (!clean)
                throw new ShareException(Fault.Restore);
            feedback.Trace?.Invoke(LinkEvent.RecoveryCompleted);
        }
    }
}

internal sealed class StationLink(IStationPlatform platform, Station station, Offer offer, bool automatic, string negotiatedMac)
{
    internal static readonly IPAddress Sentinel = IPAddress.Parse("1.1.1.1");
    private readonly List<IAdjustment> leases = [];
    internal string Name => station.Name;
    internal string Mac => station.Mac;
    // The phone indexes a V1 group by the GC base address it accepted
    // before joining. The associated interface can use a per-SSID address.
    // Validate the live interface with Mac, never with the earlier address.
    internal string NegotiatedMac => negotiatedMac.ToLowerInvariant();
    internal ClientAdvertisement Advertisement(bool bluetoothStart)
    {
        if (!OwnsControlAddress())
            throw new ShareException(IsOwned() ? Fault.AddressLost : Fault.NetworkChanged);
        if (!WifiFacts.ValidMac(Mac) || WifiFacts.Same(Mac, offer.OwnerMac) || WifiFacts.Same(Mac, offer.Bssid))
            throw new ShareException(Fault.WifiIdentity);
        return new(Mac.ToLowerInvariant(), EndpointReuse: !bluetoothStart);
    }
    internal Offer Offer => offer;
    private IPAddress[] suggestedDns = [];
    private bool dnsApplied;
    internal IPAddress? DataSource
    {
        get; private set;
    }
    private IPAddress? control;
    private bool temporaryControl;
    private IPAddress[] previousAddresses = [];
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
    private void RequireAddresses()
    {
        var assigned = platform.Assigned(Name);
        if (control == null || !assigned.Contains(control) || DataSource != null && !assigned.Contains(DataSource))
            throw new ShareException(Fault.AddressLost);
    }
    internal bool OwnsControlAddress() => control != null && IsOwned() && Contains(control);
    internal Traffic Counters() => platform.Counters(Name);
    private async Task ApplyAsync(Adjustment kind, CancellationToken token, IPAddress[]? dns = null,
        bool onlyIfDnsMissing = false, IPAddress[]? observedDns = null)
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
            RequireAddresses();
            if (DataSource == null)
                throw new ShareException(Fault.AddressLost);
            if (kind == Adjustment.Dns)
            {
                if (!await NeedsDnsChangeAsync(change.Dns, onlyIfDnsMissing, token, observedDns))
                    return;
            }
            else
            {
                if (await GatewayPresentAsync(token, allowAbsent: true))
                    return;
                var phone = await PhonePathAsync(token);
                if (phone is not (RouteState.Direct or RouteState.ViaPhone))
                    throw PhonePathError(phone);
            }
            await RequireOwnedAsync(token);
            RequireAddresses();
            applied = await lease.ActivateAsync(change, token);
            if (!applied && kind == Adjustment.Gateway)
            {
                // DHCP won the final race with route add. Never adopt its
                // route as ours to delete. Validate both lookups first.
                await GatewayPresentAsync(token, allowAbsent: false);
                return;
            }
            if (!applied)
                throw new ShareException(kind == Adjustment.Dns ? Fault.Dns : Fault.RouteSetup);
            lock (leases)
                leases.Add(lease);
            if (kind == Adjustment.Dns)
                dnsApplied = true;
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
    private async Task<RouteState> PhonePathAsync(CancellationToken token)
    {
        var path = await platform.RouteAsync(offer.OwnerIp, token, RouteTarget.Phone);
        if (path == null)
            return RouteState.Missing;
        if (path.Interface != Name)
            throw path.Conflict(Name, RouteTarget.Phone, Fault.AddressConflict);
        return path.Gateway == null ? RouteState.Direct :
            path.Gateway.Equals(offer.OwnerIp) ? RouteState.ViaPhone : RouteState.OtherGateway;
    }
    private static ShareException PhonePathError(RouteState state) =>
        new RouteDetails(RouteTarget.Phone, state).Failure(state == RouteState.Missing ? Fault.RouteMissing : Fault.OtherRoute);

    private void CheckEgress(PathInfo? route, PathInfo? egress)
    {
        if (route != null && !route.Matches(Name, offer.OwnerIp))
            throw route.Conflict(Name, RouteTarget.Default);
        if (egress != null && !egress.Matches(Name, offer.OwnerIp))
            throw egress.Conflict(Name, RouteTarget.Internet);
    }

    // During an administrator prompt macOS can publish a new DHCP route.
    // A single matching lookup does not prove that both paths are ready.
    // Never add a competing default after either lookup found a route.
    private async Task<bool> GatewayPresentAsync(CancellationToken token, bool allowAbsent)
    {
        for (int attempt = 0; ; attempt++)
        {
            if (attempt > 0)
            {
                await platform.WaitAsync(100, token);
                await RequireOwnedAsync(token);
            }
            var current = await platform.RouteAsync(null, token, RouteTarget.Default);
            var egress = await platform.RouteAsync(Sentinel, token, RouteTarget.Internet);
            CheckEgress(current, egress);
            if (current != null && egress != null)
                return true;
            if (allowAbsent && attempt == 0 && current == null && egress == null)
                return false;
            if (attempt == 10)
                throw new RouteDetails(current == null ? RouteTarget.Default : RouteTarget.Internet, RouteState.Missing)
                    .Failure(Fault.RouteMissing);
        }
    }

    internal async Task PrepareAsync(IPAddress[] previous, IAdjustment? early, IFeedback feedback, CancellationToken token)
    {
        long start = Environment.TickCount64;
        void Report(Phase phase, AddressSource? source = null, RouteState? path = null) =>
            feedback.Report(new(phase, Address: new(offer.Dhcp, offer.ClientIp != null, early != null,
                Environment.TickCount64 - start, source), Route: path.HasValue ? new(RouteTarget.Phone, path.Value) : null));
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
            // A static /24 does not have to exist before its alias is added.
            // Still refuse an existing route through a different interface.
            var before = await PhonePathAsync(token);
            if (early == null)
                Report(Phase.AuthorizeAddress, path: before);
            var lease = early ?? await platform.RequestChangeAsync(Name, change, token);
            lock (leases)
                leases.Add(lease);
            // DHCP can finish, or the AP can disappear, during authorization.
            await RequireOwnedAsync(token);
            var approved = await PhonePathAsync(token);
            address = await FindAddressAsync(previous, token);
            if (address == null)
            {
                Report(Phase.ApplyAddress, path: approved);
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
            if (!Contains(address))
                continue;
            var path = await PhonePathAsync(token);
            if (path is RouteState.Direct or RouteState.ViaPhone)
            {
                await RequireOwnedAsync(token);
                control = address;
                temporaryControl = temporary;
                previousAddresses = previous;
                return;
            }
            if (i == 12)
                throw PhonePathError(path);
        }
        throw new ShareException(Fault.AddressSetup);
    }
    // A new address may be visible before a usable local path exists.
    // Only retry the TCP connect, never an identity or application message.
    internal async Task<TcpClient> OpenControlAsync(IFeedback ui, CancellationToken token,
        Func<TcpClient, CancellationToken, Task>? dial = null)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(18));
        var ct = budget.Token;
        int[] delays = [200, 450, 850];
        try
        {
            for (int attempt = 0; ; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                await RequireOwnedAsync(ct);
                RequireAddresses();
                if (attempt > 0)
                {
                    if (Contains(offer.OwnerIp) || platform.SubnetInUseElsewhere(Name, offer.OwnerIp))
                        throw new ShareException(Fault.AddressConflict);
                    var path = await PhonePathAsync(ct);
                    if (path is not (RouteState.Direct or RouteState.ViaPhone))
                        throw PhonePathError(path);
                    await RequireOwnedAsync(ct);
                    RequireAddresses();
                }
                var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
                bool connected = false;
                try
                {
                    if (dial == null)
                    {
                        client.Client.Bind(new IPEndPoint(ControlAddress, 0));
                        await client.ConnectAsync(offer.OwnerIp, offer.AuthPort, ct);
                    }
                    else await dial(client, ct);
                    ct.ThrowIfCancellationRequested();
                    await RequireOwnedAsync(ct);
                    RequireAddresses();
                    connected = true;
                    return client;
                }
                catch (SocketException error)
                {
                    ct.ThrowIfCancellationRequested();
                    if (error.SocketErrorCode == SocketError.AccessDenied)
                        throw new ShareException(Fault.LocalNetwork);
                    if (error.SocketErrorCode is not (SocketError.HostUnreachable or SocketError.NetworkUnreachable))
                        throw new ShareException(Fault.TcpUnreachable);
                    var route = new RouteDetails(RouteTarget.Phone, error.SocketErrorCode == SocketError.HostUnreachable
                        ? RouteState.HostUnreachable : RouteState.NetworkUnreachable);
                    if (attempt >= delays.Length)
                        throw route.Failure(Fault.TcpUnreachable);
                    ui.Report(new(Phase.LinkAuthentication, Route: route));
                }
                finally
                {
                    if (!connected) client.Dispose();
                }
                await platform.WaitAsync(delays[attempt], ct);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new ShareException(Fault.TcpUnreachable);
        }
    }
    internal async Task<AssignedSharingSource> SelectSourceAsync(CancellationToken token, LinkTrace? trace = null)
    {
        // On macOS a static GC invitation and an actual DHCP lease can
        // coexist on the same interface. The TCP control socket must keep
        // its address, but the phone must approve the source the kernel
        // will actually use for unbound Internet sockets. Do this once,
        // before submitting the route, not as a retry after approval.
        int limit = temporaryControl ? 32 : 0;
        IPAddress? candidate = null;
        bool sawGateway = false;
        for (int attempt = 0; ; attempt++)
        {
            if (attempt > 0) await platform.WaitAsync(150, token);
            await RequireOwnedAsync(token);
            RequireAddresses();
            if (Contains(offer.OwnerIp) || platform.SubnetInUseElsewhere(Name, offer.OwnerIp))
                throw new ShareException(Fault.AddressConflict);
            var route = await platform.RouteAsync(null, token, RouteTarget.Default);
            var egress = await platform.RouteAsync(Sentinel, token, RouteTarget.Internet);
            CheckEgress(route, egress);
            sawGateway |= route != null || egress != null;
            IPAddress? source;
            RouteTarget target;
            if (route != null && egress != null)
            {
                target = RouteTarget.Internet;
                source = platform.SourceTo(Sentinel);
                if (temporaryControl && source != null && !source.Equals(candidate))
                {
                    if (attempt > limit)
                        throw new RouteDetails(target, RouteState.OtherSource).Failure(Fault.OtherRoute);
                    candidate = source;
                    continue; // Require two matching snapshots of the new path.
                }
            }
            else
            {
                candidate = null;
                var phone = await PhonePathAsync(token);
                if (phone is not (RouteState.Direct or RouteState.ViaPhone))
                    throw PhonePathError(phone);
                if (attempt < limit)
                {
                    if (attempt == 0) trace?.Invoke(LinkEvent.WaitingForSystemRoute);
                    continue;
                }
                if (sawGateway)
                    throw new RouteDetails(route == null ? RouteTarget.Default : RouteTarget.Internet,
                        RouteState.Missing).Failure(Fault.RouteMissing);
                target = RouteTarget.Phone;
                // No system default. Prefer the current Wi-Fi service's
                // assigned address if DHCP published one without a router.
                // A manual gateway still needs the phone and macOS approvals.
                source = temporaryControl ? await platform.PrimaryAddressAsync(Name, token) : null;
                if (source != null) trace?.Invoke(LinkEvent.ServiceSource);
                else
                {
                    source = platform.SourceTo(offer.OwnerIp);
                    trace?.Invoke(LinkEvent.DirectSource);
                }
            }
            if (source == null)
                throw new RouteDetails(target, RouteState.Missing).Failure(Fault.RouteMissing);
            if (!WifiFacts.SameSubnet(source, offer.OwnerIp) || source.Equals(offer.OwnerIp) || !Contains(source) ||
                temporaryControl && !source.Equals(control) && previousAddresses.Contains(source))
                throw new RouteDetails(target, RouteState.OtherSource).Failure(Fault.AddressConflict);
            await RequireOwnedAsync(token);
            RequireAddresses();
            if (!Contains(source))
                throw new ShareException(Fault.AddressLost);
            if (target == RouteTarget.Internet)
                trace?.Invoke(LinkEvent.SystemRouteSelected);
            trace?.Invoke(source.Equals(control) ? LinkEvent.SharedSource : LinkEvent.DistinctSource);
            DataSource = source;
            return new(Name, source, station.Index);
        }
    }
    internal async Task ConfigureAsync(DataCallSetup.Response config, CancellationToken token)
    {
        await RequireOwnedAsync(token);
        if (DataSource == null || !config.ConfigurationCandidate)
            throw new ShareException(Fault.MobileConfiguration);
        RequireAddresses();
        var route = await platform.RouteAsync(null, token, RouteTarget.Default);
        if (route == null)
            await ApplyAsync(Adjustment.Gateway, token);
        else if (!route.Matches(Name, offer.OwnerIp))
            throw route.Conflict(Name, RouteTarget.Default);
        await ConfirmPathAsync(Sentinel, token, waitForRoute: true);
        suggestedDns = config.Dnses.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => IPAddress.TryParse(s, out var a) && a.ToString() == s ? a : null)
            .OfType<IPAddress>().Where(InternetCheck.UsableResolver).Distinct().Take(3).ToArray();
        if ((await platform.DnsAsync(token)).Count == 0)
            await UsePhoneDnsAsync(token, onlyIfMissing: true);
    }
    internal async Task<bool> CanUsePhoneDnsAsync(CancellationToken token)
    {
        if (automatic || dnsApplied || suggestedDns.Length == 0)
            return false;
        return suggestedDns.Except(await platform.DnsAsync(token)).Any();
    }
    internal async Task<bool> TryVerifiedDnsAsync(InternetCheck check, CancellationToken token, LinkTrace? trace)
    {
        if (automatic || dnsApplied || suggestedDns.Length == 0) return false;
        var before = (await platform.DnsAsync(token)).ToArray();
        var candidates = suggestedDns.Except(before).ToArray();
        if (candidates.Length == 0) return false;
        trace?.Invoke(LinkEvent.CheckingPhoneDns);
        var verified = await check.CheckPhoneDnsAsync(this, candidates, token, trace);
        if (verified == null) return false;
        // Never infer permission to replace a new DHCP or user resolver
        // from a failure on an earlier snapshot.
        if (await NeedsDnsChangeAsync([verified], false, token, before))
            await ApplyAsync(Adjustment.Dns, token, [verified], observedDns: before);
        trace?.Invoke(dnsApplied ? LinkEvent.DnsActivated : LinkEvent.DnsChangedDuringProbe);
        return true; // Recheck both system resolution and HTTPS, even after a race.
    }
    internal async Task UsePhoneDnsAsync(CancellationToken token, bool onlyIfMissing = false)
    {
        if (dnsApplied)
            return;
        if (suggestedDns.Length == 0)
            throw new ShareException(Fault.Dns);
        if (await NeedsDnsChangeAsync(suggestedDns, onlyIfMissing, token))
            await ApplyAsync(Adjustment.Dns, token, suggestedDns, onlyIfMissing);
    }
    private async Task<bool> NeedsDnsChangeAsync(IPAddress[] proposed, bool onlyIfMissing, CancellationToken token,
        IPAddress[]? observedDns = null)
    {
        bool Needed(IReadOnlyList<IPAddress> active) =>
            (observedDns == null || active.SequenceEqual(observedDns)) &&
            (!onlyIfMissing || active.Count == 0) && !proposed.All(active.Contains);

        if (!Needed(await platform.DnsAsync(token)))
            return false;
        foreach (var server in proposed)
            await ConfirmPathAsync(server, token, RouteTarget.Dns);

        // Each resolver lookup may run a separate system command. Recheck
        // the default and read DNS last, both before prompting and on return.
        await ConfirmPathAsync(Sentinel, token);
        return Needed(await platform.DnsAsync(token));
    }
    internal async Task ConfirmPathAsync(IPAddress target, CancellationToken token, RouteTarget check = RouteTarget.Internet,
        bool waitForRoute = false)
    {
        // Wait only for a missing entry after gateway setup. Never wait out
        // an observed tunnel, another interface or a mismatched source.
        for (int attempt = 0; ; attempt++)
        {
            await RequireOwnedAsync(token);
            RequireAddresses();
            if (DataSource == null)
                throw new ShareException(Fault.AddressLost);
            // A specific host route may survive a change of the default.
            // Never infer the system-wide path from the sentinel alone.
            bool checkDefault = check == RouteTarget.Internet;
            var current = checkDefault ? await platform.RouteAsync(null, token, RouteTarget.Default) : null;
            var path = await platform.RouteAsync(target, token, check);
            if (checkDefault)
                CheckEgress(current, path);
            if (path == null || checkDefault && current == null)
            {
                if (waitForRoute && attempt < 10)
                {
                    await platform.WaitAsync(100, token);
                    continue;
                }
                throw new RouteDetails(checkDefault && current == null ? RouteTarget.Default : check, RouteState.Missing)
                    .Failure(Fault.RouteMissing);
            }
            bool direct = WifiFacts.SameSubnet(target, offer.OwnerIp) && path.Gateway == null;
            if (path.Interface != Name || !direct && !path.Matches(Name, offer.OwnerIp))
                throw path.Conflict(Name, check);
            var actual = platform.SourceTo(target);
            if (actual == null)
                throw new RouteDetails(check, RouteState.Missing).Failure(Fault.RouteMissing);
            if (!DataSource.Equals(actual))
                throw new RouteDetails(check, RouteState.OtherSource).Failure(Fault.OtherRoute);
            await RequireOwnedAsync(token);
            RequireAddresses();
            return;
        }
    }
    internal async Task<IReadOnlyList<IPAddress>> DnsAsync(CancellationToken token)
    {
        var current = await platform.DnsAsync(token);
        // Probes try two resolvers. Keep the system preference first unless
        // an override is active, and reserve a fallback for an already active
        // phone resolver even if scutil listed it third or later.
        var phone = suggestedDns.Intersect(current);
        return (dnsApplied ? phone : current.Take(1).Union(phone)).Union(current).ToArray();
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
                RequireAddresses();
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
