using System.Security.Cryptography;
using System.Text.Json;
using HwCommShare.Independent.Protocol;

namespace HwCommShare.Independent;

public sealed partial class BrProxyApplicationService
{
    // Use the normal byte-session open from SessionProbe, on the current
    // authenticated BR connection. The same pump handles initial, signal and
    // user traffic. No second physical reader or TCP auto open is started.
    private readonly TaskCompletionSource? initialOpen;
    private readonly Queue<ConnectionFrame> beforeInitialAck = new();
    private Session? initialSession;
    private SharedModemRuntime? initialOwner;
    internal Task InitialOpen => initialOpen?.Task ?? throw new InvalidOperationException("No BR open requested.");

    internal sealed class OpenRejected(int result) : IOException("Phone declined the Bluetooth session.")
    {
        internal int Result => result;
    }

    private async Task StartWithInitialAsync(SharedModemRuntime modem)
    {
        try
        {
            initialOwner = modem;
            initialSession = await OpenInitialAsync();
            sessions.Add(initialSession.Local, initialSession);
            progress?.Invoke(SharingEvent.InitialVerified);
            initialOpen!.SetResult();
            await ReadAsync();
        }
        catch (Exception ex) when (!initialOpen!.Task.IsCompleted)
        {
            initialOpen.TrySetException(ex);
        }
        finally
        {
            // Unlike incoming channels this session is consumed in the
            // single pump, so there is no separate handler to join.
            initialSession?.Done.TrySetResult();
        }
    }

    private async Task<Session> OpenInitialAsync()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(life.Token);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        // The paired connection may outlive another application session.
        // Follow the upstream initiator's range and reserve this ID for the
        // whole lifetime, even if the initial application closes immediately.
        short local = (short)RandomNumberGenerator.GetInt32(1, 32766);
        if (!used.Add(local)) throw new InvalidOperationException("Initial channel ID is already in use.");
        string identity = DeviceManagerProtocol.NewChannelIdentity();
        byte[] applicationKey = RandomNumberGenerator.GetBytes(32);
        bool transferred = false;
        try
        {
            var open = AuthenticatedProxyProtocol.CreateHandshake(local, identity, ownUuid, "org.hwcommshare.independent",
                SessionProbe.AutoSession, SessionProbe.AutoSession, applicationKey, key.Span, authSequence,
                pid, uid, AuthenticatedProxyProtocol.ByteBusinessType);
            await Send(open, 3, limit.Token);
            progress?.Invoke(SharingEvent.InitialConnected);
            while (true)
            {
                var frame = await inbox.ReadFrameAsync(TimeSpan.FromSeconds(10), limit.Token);
                if (frame.Module != DeviceManagerProtocol.ConnectionModule)
                    throw new InvalidDataException("Incorrect BR module.");
                var packet = DeviceManagerProtocol.Parse(frame.Payload);
                if (packet.Type == 1)
                {
                    // A signal open can overtake the ACK. Retain only bounded
                    // ciphertext and never acknowledge it before verification.
                    if (beforeInitialAck.Count >= BrSessionInbox.Capacity)
                        throw new InvalidDataException("Too many early BR opens.");
                    beforeInitialAck.Enqueue(frame);
                    continue;
                }
                if (packet.ReceiverChannelId != local)
                    continue;
                if (packet.Type is not (2 or 3))
                    throw new InvalidDataException("Expected a Bluetooth session reply.");
                using var reply = AuthenticatedProxyProtocol.DecryptControl(packet, key.Span, authSequence);
                var root = reply.RootElement;
                // An authenticated reset during the handshake can carry
                // a failure code. Match this open's identity first. After
                // the ACK a reset closes only the initial application.
                if (packet.Type == 3 && (!root.TryGetProperty("IDENTITY", out var channel) ||
                    channel.ValueKind != JsonValueKind.String || !channel.ValueEquals(identity)))
                    throw new InvalidDataException("Bluetooth reset identity mismatch.");
                if (AuthenticatedProxyProtocol.TryGetHandshakeError(root, out int error))
                {
                    if (error == 0 || root.TryGetProperty("ERROR_CODE", out var other) &&
                        (!other.TryGetInt32(out int alternate) || alternate != error))
                        throw new InvalidDataException("Ambiguous Bluetooth error reply.");
                    throw new OpenRejected(error);
                }
                if (packet.Type == 3)
                    throw new InvalidDataException("Bluetooth session closed before its reply.");
                short remote = AuthenticatedProxyProtocol.ValidateHandshakeAck(packet, root, local, identity, peerUuid);
                int mtu = InitialMtu(root);
                var metadata = new AuthenticatedProxyProtocol.IncomingHandshake(remote, identity, SessionProbe.AutoSession,
                    SessionProbe.AutoSession, applicationKey, mtu, AuthenticatedProxyProtocol.ByteBusinessType, 0);
                var established = new Session(this, local, metadata, key, authSequence);
                transferred = true;
                return established;
            }
        }
        catch (OperationCanceledException) when (!life.IsCancellationRequested)
        {
            throw new TimeoutException("Bluetooth session reply timed out.");
        }
        finally
        {
            if (!transferred)
                CryptographicOperations.ZeroMemory(applicationKey);
        }
    }

    private static int InitialMtu(JsonElement root)
    {
        foreach (var name in new[] { "SRC_BUS_NAME", "DST_BUS_NAME" })
            if (root.TryGetProperty(name, out var field) && !field.ValueEquals(SessionProbe.AutoSession))
                throw new InvalidDataException("Unexpected Bluetooth session in reply.");
        if (root.TryGetProperty("BUSINESS_TYPE", out var type) && type.GetInt32() != AuthenticatedProxyProtocol.ByteBusinessType)
            throw new NotSupportedException("Expected a Bluetooth byte session.");
        int mtu = root.TryGetProperty("MTU_SIZE", out var value) ? value.GetInt32() : 0;
        if (mtu < 0)
            throw new InvalidDataException("Invalid Bluetooth session MTU.");
        return mtu == 0 ? AuthenticatedProxyProtocol.LocalApplicationMtu :
            Math.Min(mtu, AuthenticatedProxyProtocol.LocalApplicationMtu);
    }

    private void ValidateRepeatedAck(DeviceManagerProtocol.Packet packet, Session session)
    {
        using var reply = AuthenticatedProxyProtocol.DecryptControl(packet, key.Span, authSequence);
        short remote = AuthenticatedProxyProtocol.ValidateHandshakeAck(packet, reply.RootElement, session.Local,
            session.Incoming.Identity, peerUuid);
        if (session.Incoming.PeerChannelId != remote || InitialMtu(reply.RootElement) != session.Mtu)
            throw new InvalidDataException("Bluetooth session reply changed.");
    }
}
