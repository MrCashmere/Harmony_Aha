using System.Text.Json;

namespace HwCommShare.Independent;

/// <summary>Retains the existing owned local link for its authenticated peer. It never creates a group.</summary>
public sealed class OwnedP2pLinkLease : IDisposable
{
    internal const int Disconnect = 5, Connect = 8, Reuse = 12, InterfaceQuery = 30, InterfaceResponse = 31, ForceDisconnect = 32;
    private readonly P2pAuthenticatedContext peer;
    private readonly string ownMac, peerMac;
    private readonly Func<bool> ownedLinkAlive;
    private readonly object gate = new();
    private int remoteUses;
    private string? confirmedClient;
    private bool disposed;

    // A client routing both BR and Wi-Fi controls owns a single V1 group.
    // Other callers retain their existing idempotent, single-transport policy.
    internal Action? PeerDisconnected { get; init; }
    // Only the GC that actually joined the group can validate a subsequent
    // GO_INFO request. A Windows GO and the standalone probes do not opt in.
    internal string? AssociatedClientMac { get; init; }
    internal Func<JsonElement, string, System.Net.IPAddress?>? CheckGroup { get; init; }
    public OwnedP2pLinkLease(P2pAuthenticatedContext peer, string actualLocalMac, Func<bool> ownedLinkAlive)
    {
        if (!Mac(actualLocalMac) || !Mac(peer.PeerP2pMac ?? ""))
            throw new InvalidDataException("Owned link and authenticated peer MACs are required.");
        this.peer = peer;
        ownMac = actualLocalMac.ToLowerInvariant();
        peerMac = peer.PeerP2pMac!.ToLowerInvariant();
        this.ownedLinkAlive = ownedLinkAlive;
        EnsureOwned();
    }
    public bool RemoteUseRetained
    {
        get { lock (gate) return !disposed && (remoteUses > 0 || confirmedClient != null) && ownedLinkAlive(); }
    }
    private static bool Mac(string value) => value.Length == 17 &&
        value.Split(':').All(x => x.Length == 2 && x.All(char.IsAsciiHexDigit)) &&
        value != "00:00:00:00:00:00" && !value.Equals("FF:FF:FF:FF:FF:FF", StringComparison.OrdinalIgnoreCase);
    internal void EnsureOwned()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            _ = peer.Key;
            if (!ownedLinkAlive())
                throw new InvalidOperationException("The owned link is no longer live.");
        }
    }
    internal SharingEvent CheckOwner(JsonElement response)
    {
        EnsureOwned();
        if (response.TryGetProperty("KEY_RESULT", out var result) && result.GetInt32() != 0)
            return SharingEvent.OwnerNoAddress;
        // V1 SendInterfaceInfoResponse uses KEY_GC_IP for the responder's
        // interface, even when the responder is the group owner.
        var info = WifiDirectNegotiation.ReadInterfaceFields(response, allowMissing: true);
        if (info.MacPresent && !string.Equals(info.Mac, peerMac, StringComparison.OrdinalIgnoreCase) ||
            info.Ipv4Present && info.Ip != peer.PeerAddress.ToString())
            return SharingEvent.OwnerChanged;
        return info.MacPresent && info.Ipv4Present ? SharingEvent.OwnerConfirmed : SharingEvent.OwnerNoAddress;
    }
    // A V1 group owner can open a return lane with CMD_CONN_V1_REQ instead
    // of CMD_REUSE_REQ. Acknowledge only its original, still-live group.
    // A repeated invitation on either control stream is the same use.
    internal byte[]? ConfirmGroup(JsonElement request)
    {
        lock (gate)
        {
            EnsureOwned();
            if (CheckGroup == null || request.GetProperty("KEY_COMMAND_TYPE").GetInt32() != Connect ||
                !request.TryGetProperty("KEY_MAC", out var mac) || mac.ValueKind != JsonValueKind.String ||
                !string.Equals(mac.GetString(), peerMac, StringComparison.OrdinalIgnoreCase) ||
                !request.TryGetProperty("KEY_GC_MAC", out var gc) || gc.ValueKind != JsonValueKind.String)
                return null;
            // A repeated invitation can name the reserved GC or the station
            // the owner now sees on the group. Neither a peer-provided alias
            // nor an earlier association may change the negotiated base MAC.
            string clientMac = ownMac;
            if (!string.Equals(gc.GetString(), ownMac, StringComparison.OrdinalIgnoreCase))
            {
                if (AssociatedClientMac is not { } live || !Mac(live) ||
                    string.Equals(live, peerMac, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(gc.GetString(), live, StringComparison.OrdinalIgnoreCase))
                    return null;
                clientMac = live.ToLowerInvariant();
            }
            if (CheckGroup(request, clientMac) is not { } address)
                return null;
            TcpDirectProtocol.ValidateAddress(address);
            if (address.Equals(peer.PeerAddress))
                throw new InvalidDataException("The local and peer group addresses must differ.");
            // Both ProcessConnectResponseAsGo and ProcessReuseResponse
            // resolve KEY_MAC against the same owner-side link. Keep the
            // validated target until that invitation's use is released.
            confirmedClient = clientMac;
            return JsonSerializer.SerializeToUtf8Bytes(new
            {
                KEY_VERSION = 2, KEY_COMMAND_TYPE = 9, KEY_CONTENT_TYPE = 3, KEY_RESULT = 0,
                KEY_MAC = clientMac, KEY_IP = address.ToString(), KEY_GC_IP = address.ToString()
            });
        }
    }
    // V1 may ask for the interface again before opening the callback. Only
    // describe this authenticated group and the live listener. Without an
    // explicit, validated invitation the original reservation still applies.
    internal byte[]? InterfaceReply(JsonElement message, System.Net.IPAddress local)
    {
        lock (gate)
        {
            EnsureOwned();
            if (message.GetProperty("KEY_COMMAND_TYPE").GetInt32() != InterfaceQuery ||
                !message.TryGetProperty("KEY_INTERFACE_NAME", out var name) || !name.ValueEquals("p2p0") ||
                message.TryGetProperty("KEY_MAC", out var mac) &&
                !string.Equals(mac.GetString(), peerMac, StringComparison.OrdinalIgnoreCase))
                return null;
            TcpDirectProtocol.ValidateAddress(local);
            if (local.Equals(peer.PeerAddress))
                throw new InvalidDataException("Cannot advertise the remote address as a local interface.");
            return JsonSerializer.SerializeToUtf8Bytes(new
                { KEY_COMMAND_TYPE = 31, KEY_MAC = confirmedClient ?? ownMac, KEY_GC_IP = local.ToString() });
        }
    }
    internal byte[]? Handle(JsonElement message)
    {
        lock (gate)
        {
            EnsureOwned();
            if (!message.TryGetProperty("KEY_MAC", out var mac) ||
                !string.Equals(mac.GetString(), peerMac, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Reuse request does not match the authenticated link MAC.");
            int command = message.GetProperty("KEY_COMMAND_TYPE").GetInt32();
            if (command == Reuse)
            {
                remoteUses = PeerDisconnected == null ? 1 : checked(remoteUses + 1);
                return JsonSerializer.SerializeToUtf8Bytes(new { KEY_COMMAND_TYPE = 19, KEY_RESULT = 0, KEY_MAC = confirmedClient ?? ownMac });
            }
            if (command == Disconnect && remoteUses > 0)
            {
                --remoteUses;
                return null;
            }
            if (command == Disconnect && confirmedClient != null)
            {
                confirmedClient = null;
                return null;
            }
            if (command != Disconnect && !(command == ForceDisconnect && PeerDisconnected != null))
                throw new NotSupportedException("Unsupported owned-link lease operation.");
            if (PeerDisconnected == null)
                return null;
            disposed = true;
            remoteUses = 0;
            confirmedClient = null;
        }
        // Never run owner cancellation under the lease lock.
        PeerDisconnected();
        return null;
    }
    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            remoteUses = 0;
            confirmedClient = null;
        }
    }
}
