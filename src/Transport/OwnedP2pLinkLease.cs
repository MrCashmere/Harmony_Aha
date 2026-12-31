using System.Text.Json;

namespace HwCommShare.Independent;

/// <summary>Retains the existing owned local link for its authenticated peer. It never creates a group.</summary>
public sealed class OwnedP2pLinkLease : IDisposable
{
    internal const int Disconnect = 5, Reuse = 12, InterfaceQuery = 30, ForceDisconnect = 32;
    private readonly P2pAuthenticatedContext peer;
    private readonly string ownMac, peerMac;
    private readonly Func<bool> ownedLinkAlive;
    private readonly object gate = new();
    private int remoteUses;
    private bool disposed;

    // A client routing both BR and Wi-Fi controls owns a single V1 group.
    // Other callers retain their existing idempotent, single-transport policy.
    internal Action? PeerDisconnected { get; init; }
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
        get { lock (gate) return !disposed && remoteUses > 0 && ownedLinkAlive(); }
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
    // V1 may ask for the interface again before opening the callback. Only
    // describe this authenticated group, using its original negotiation MAC
    // and the control address of the live listener. No other adapters.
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
                { KEY_COMMAND_TYPE = 31, KEY_MAC = ownMac, KEY_GC_IP = local.ToString() });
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
                return JsonSerializer.SerializeToUtf8Bytes(new { KEY_COMMAND_TYPE = 19, KEY_RESULT = 0, KEY_MAC = ownMac });
            }
            if (command == Disconnect && remoteUses > 0)
            {
                --remoteUses;
                return null;
            }
            if (command != Disconnect && !(command == ForceDisconnect && PeerDisconnected != null))
                throw new NotSupportedException("Unsupported owned-link lease operation.");
            if (PeerDisconnected == null)
                return null;
            disposed = true;
            remoteUses = 0;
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
        }
    }
}
