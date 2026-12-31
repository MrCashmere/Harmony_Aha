using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using HwCommShare.Independent;

namespace CommShare.Mac;

// The phone can request reuse and the TCP callback endpoint over an existing
// authenticated BR link. The sole BR reader remains with PhoneGroup. Publish
// the service only while the matching P2P authentication and listener are live.
internal sealed class PhoneCallbacks
{
    private readonly object gate = new();
    private Active? active;
    private TaskCompletionSource? registering;
    private bool waited, expired;

    // Once the proof is verified, the peer can act on the GC NodeInfo
    // before the TCP continuation has published its listener. Let a single
    // in-flight BR request await that publication, within the peer's 2 s timer.
    internal void ExpectListener()
    {
        lock (gate)
            registering ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal async ValueTask AwaitListenerAsync(Task station, CancellationToken token)
    {
        Task? pending;
        lock (gate)
        {
            pending = registering?.Task;
            if (pending is not { IsCompleted: false })
                return;
            waited = true;
        }
        try
        {
            await Task.WhenAny(pending, station).WaitAsync(TimeSpan.FromMilliseconds(1200), token);
        }
        catch (TimeoutException)
        {
            // Do not hold up the sole BR reader for more requests. The
            // callback itself still requires a live authenticated registration.
            lock (gate)
                expired |= registering?.TrySetResult() == true;
        }
    }

    private sealed class Active(PhoneCallbacks owner, OwnedP2pLinkLease lease, StationLink link,
        TcpListener listener, int uid, ChannelProgress progress, CancellationToken token) : IDisposable
    {
        internal OwnedP2pLinkLease Lease => lease;
        internal ChannelProgress Progress => progress;
        internal byte[] Reply(ReadOnlySpan<byte> request)
        {
            _ = TcpDirectProtocol.ParseEndpointRequest(request, link.Offer.OwnerIp, link.ControlAddress);
            var point = Check();
            return TcpDirectProtocol.CreateEndpointReply(point.Address, point.Port, uid);
        }
        internal IPEndPoint Check()
        {
            return CheckListener(link, listener, token);
        }
        public void Dispose()
        {
            lock (owner.gate)
                if (ReferenceEquals(owner.active, this))
                    owner.active = null;
        }
    }

    internal static IPEndPoint CheckListener(StationLink link, TcpListener listener, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!link.OwnsControlAddress())
            throw new ShareException(link.IsOwned() ? Fault.AddressLost : Fault.NetworkChanged);
        if (listener.LocalEndpoint is not IPEndPoint point || !point.Address.Equals(link.ControlAddress) ||
            point.Port <= 0 || !listener.Server.IsBound ||
            Convert.ToInt32(listener.Server.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.AcceptConnection)) != 1)
            throw new ShareException(Fault.DataChannel);
        return point;
    }

    internal IDisposable Register(OwnedP2pLinkLease lease, StationLink link, TcpListener listener, int uid,
        ChannelProgress progress, CancellationToken token)
    {
        lock (gate)
        {
            if (active != null)
                throw new InvalidOperationException("Business listener already registered.");
            if (waited)
                progress.Record(expired ? SharingEvent.EarlyCallbackExpired : SharingEvent.EarlyCallback);
            active = new(this, lease, link, listener, uid, progress, token);
            registering?.TrySetResult();
            return active;
        }
    }

    internal byte[]? InterfaceReply(JsonElement request)
    {
        lock (gate)
            return active?.Lease.InterfaceReply(request, active.Check().Address);
    }

    internal byte[]? ConfirmGroup(JsonElement request)
    {
        lock (gate)
        {
            if (active == null)
                return null;
            var response = active.Lease.ConfirmGroup(request);
            active.Progress.Record(response == null ? SharingEvent.GroupMismatch : SharingEvent.BluetoothGroup);
            return response;
        }
    }

    internal byte[]? Reuse(JsonElement request)
    {
        lock (gate)
        {
            if (active == null)
                return null;
            active.Check();
            var response = active.Lease.Handle(request);
            active.Progress.Record(SharingEvent.BluetoothReuse);
            return response;
        }
    }

    internal bool Release(JsonElement request)
    {
        lock (gate)
        {
            if (active == null || !active.Lease.RemoteUseRetained)
                return false;
            active.Lease.Handle(request);
            return true;
        }
    }

    internal ConnectionFrame? Reply(AuthenticatedSessionContext br, ConnectionFrame frame, long sequence)
    {
        lock (gate)
        {
            if (active == null)
                return null;
            if (frame.Module != SoftBusFrames.DeviceAuthModule || !P2pAuthSequence.IsPeer(P2pAuthRole.Client, frame.Sequence) ||
                frame.Payload.Length > TcpDirectProtocol.MaximumJsonBytes + SoftBusFrames.HeaderLength + SoftBusSessionCipher.Overhead)
                throw new InvalidDataException("Invalid Bluetooth endpoint envelope.");
            var request = SoftBusFrames.DecodeAuthentication(frame.Payload);
            if (request.DataType != WifiDirectNegotiation.ConnectionDataType ||
                request.Module != TcpDirectProtocol.ListenModule || request.Flag != 0 || request.Sequence <= 0)
                throw new InvalidDataException("Invalid Bluetooth endpoint request.");
            var plain = SoftBusSessionCipher.Decrypt(br.Key.Span, br.AuthSequence, request.Payload);
            byte[] reply = [], cipher = [];
            try
            {
                reply = active.Reply(plain);
                cipher = SoftBusSessionCipher.Encrypt(br.Key.Span, br.AuthSequence, reply);
                var inner = new AuthenticationFrame(WifiDirectNegotiation.ConnectionDataType, TcpDirectProtocol.ListenModule,
                    request.Sequence, 1, cipher);
                active.Progress.Record(SharingEvent.BluetoothEndpoint);
                return new(SoftBusFrames.DeviceAuthModule, sequence, 3, SoftBusFrames.EncodeAuthentication(inner));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
                CryptographicOperations.ZeroMemory(reply);
                CryptographicOperations.ZeroMemory(cipher);
            }
        }
    }
}
