using System.Security.Cryptography;
using System.Text;
using CommShare.Mac;
using HwCommShare.Independent.Protocol;

namespace HwCommShare.Independent;

internal static class IndependentAuthentication
{
    internal static async Task<bool> RunAsync(IRfcommTransport transport,
        LocalIdentity identity, IndependentBinding binding, CancellationToken cancellationToken,
        Func<AuthenticatedSessionContext, CancellationToken, Task>? continuation = null, Action<AuthDetails>? observed = null,
        string? preparedClientMac = null)
    {
        if (preparedClientMac != null && (continuation == null || !WifiFacts.ValidMac(preparedClientMac)))
            throw new ShareException(Fault.WifiIdentity);
        IndependentBindingStore.ValidateBinding(binding);
        if (binding.OwnDeviceId != identity.DeviceId)
            throw new InvalidDataException("Binding belongs to another local identity.");
        using var crypto = new HiChainPskEcV1Client(binding.OwnEd25519Seed, binding.PeerPublicKey,
            Encoding.UTF8.GetBytes(identity.DeviceId), binding.PeerAuthId, binding.GroupId, keyLength: 32,
            peerUserType: binding.PeerUserType);
        long authSequence = BitConverter.ToInt64(RandomNumberGenerator.GetBytes(8)) & 0x7FFFFFFFFFFFFFFE;
        if (authSequence == 0)
            authSequence = 2;
        long connectionSequence = 0;
        int frames = 0;
        var peer = new PeerAuthentication(AuthLink.Bluetooth, observed);
        bool verified = false, continuing = false;
        byte[] key = [];
        byte[] ownNodeInfoPayload = [];
        AuthenticationFrame? pendingNodeInfo = null;
        string? peerNetworkId = null;
        bool identityReceived = false, nodeInfoReceived = false, closeAckReceived = false;
        DateTimeOffset? successDrainUntil = null, referenceRetryAt = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        var control = new BrControl();
        Task<ConnectionFrame>? read = null;
        long NextSequence() => connectionSequence += 2;
        async Task Write(ConnectionFrame frame) => await transport.WriteFrameAsync(frame, TimeSpan.FromSeconds(3), deadline.Token);
        async Task VerifyNodeInfo(AuthenticationFrame frame)
        {
            peerNetworkId = peer.VerifyNode(key, frame, binding.PeerConnDeviceId);
            if (string.IsNullOrEmpty(peerNetworkId))
                throw new ShareException(Fault.NodeValidation);
            nodeInfoReceived = true;
            peer.Report(AuthStep.CloseAck);
            await Write(AuthConversation.CreateCloseAck(authSequence, NextSequence()));
        }
        try
        {
            peer.Report(AuthStep.Identity);
            await Write(new ConnectionFrame(14, NextSequence(), 3, SoftBusFrames.EncodeAuthentication(
                new AuthenticationFrame(0xFFFF0003, 1, authSequence, 0, AuthConversation.CreateIdentityPayload(identity.DeviceId, identity.SoftBusUuid, supportInfoCompression: true)))));
            while (frames < 64)
            {
                if (!verified && crypto.Authenticated && nodeInfoReceived && closeAckReceived)
                {
                    verified = true;
                    peer.Report(AuthStep.Verified);
                    if (continuation is not null)
                    {
                        if (peerNetworkId is null || ownNodeInfoPayload.Length == 0)
                            throw new InvalidDataException("Authenticated continuation context is incomplete.");
                        continuing = true;
                        await continuation(new AuthenticatedSessionContext(transport, identity,
                            binding.PeerConnDeviceId, peer.Uuid, peerNetworkId, authSequence, key, ownNodeInfoPayload,
                            control, referenceRetryAt), cancellationToken);
                        break;
                    }
                    successDrainUntil ??= DateTimeOffset.UtcNow.AddMilliseconds(400);
                }
                read ??= transport.ReadFrameAsync(TimeSpan.FromSeconds(12), deadline.Token);
                if (successDrainUntil is not null || referenceRetryAt is not null)
                {
                    var tick = Task.Delay(100, deadline.Token);
                    var ready = await Task.WhenAny(read, tick);
                    deadline.Token.ThrowIfCancellationRequested();
                    if (ready == tick)
                    {
                        if (successDrainUntil is not null && DateTimeOffset.UtcNow >= successDrainUntil)
                            break;
                        if (referenceRetryAt is not null && DateTimeOffset.UtcNow >= referenceRetryAt)
                        {
                            await Write(control.CreateReferenceRetry());
                            referenceRetryAt = null;
                        }
                        continue;
                    }
                }
                var outer = await read;
                read = null;
                frames++;
                if (outer.Module == BrControl.Module)
                {
                    var handled = control.Handle(outer);
                    if (handled.Response is not null)
                        await Write(handled.Response);
                    if (handled.Disposition == BrControlDisposition.ReferenceRetryRequired)
                        referenceRetryAt = DateTimeOffset.UtcNow + BrControl.ReferenceRetryDelay;
                    if (handled.Disposition is BrControlDisposition.Invalid or BrControlDisposition.Unsupported or BrControlDisposition.CloseRequested)
                    {
                        break;
                    }
                    continue;
                }
                if (outer.Module != 14)
                    continue;
                var inner = SoftBusFrames.DecodeAuthentication(outer.Payload);
                if (inner.Sequence != authSequence)
                    continue;
                var packet = AuthConversation.DecodeServerFrame(outer, authSequence);
                if (packet.Kind == AuthConversationKind.EncryptedDeviceInfo)
                {
                    if (!identityReceived || nodeInfoReceived)
                        throw new InvalidDataException("Unexpected NodeInfo.");
                    if (key.Length == 0)
                    {
                        if (pendingNodeInfo is not null)
                            throw new InvalidDataException("Multiple premature NodeInfo packets.");
                        pendingNodeInfo = inner;
                    }
                    else
                        await VerifyNodeInfo(inner);
                    continue;
                }
                if (packet.Kind == AuthConversationKind.CloseAck)
                {
                    if (!crypto.Authenticated || closeAckReceived)
                        throw new InvalidDataException("Unexpected close acknowledgement.");
                    closeAckReceived = true;
                    continue;
                }
                if (packet.Kind is not (AuthConversationKind.DeviceIdentity or AuthConversationKind.HiChain))
                    throw new InvalidDataException("Unsupported authentication packet.");
                using var document = P2pAuthJson.Parse(inner.Payload);
                var root = document.RootElement;
                if (packet.Kind == AuthConversationKind.DeviceIdentity)
                {
                    peer.AcceptIdentity(root, binding.PeerConnDeviceId);
                    identityReceived = true;
                    peer.Report(AuthStep.Challenge);
                    await Write(AuthConversation.CreateHiChain(authSequence, NextSequence(), crypto.CreateAuthRequest()));
                    continue;
                }
                if (!identityReceived)
                    throw new InvalidDataException("HiChain preceded identity exchange.");
                PeerAuthentication.CheckRejection(root);
                if (peer.Step == AuthStep.Challenge)
                {
                    await Write(AuthConversation.CreateHiChain(authSequence, NextSequence(), crypto.ProcessServerResponse(root)));
                    peer.Report(AuthStep.Proof);
                }
                else if (peer.Step == AuthStep.Proof)
                {
                    key = crypto.VerifyServerConfirm(root);
                    peer.Report(AuthStep.NodeInfo);
                    ulong? localRadio = transport.LocalBluetoothAddress;
                    // Only a sharing continuation has prepared the Wi-Fi
                    // interface. Pair verification has no group or listener.
                    var ownInfo = BrNodeInfoCodec.CreateOwnNodeInfo(identity.DeviceId,
                        ownBluetoothAddress: localRadio, supportInfoCompression: true,
                        preparedClientMac: preparedClientMac);
                    ownNodeInfoPayload = ownInfo.Payload;
                    await Write(AuthConversation.CreateEncryptedDeviceInfo(authSequence, NextSequence(),
                        peer.EncryptNode(key, authSequence, ownInfo.Payload), compressed: peer.Compress));
                    if (pendingNodeInfo is not null)
                    {
                        await VerifyNodeInfo(pendingNodeInfo);
                        pendingNodeInfo = null;
                    }
                }
                else
                    throw new InvalidDataException("Unexpected HiChain message.");
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !continuing)
        {
            throw new TimeoutException("Authentication timed out.");
        }
        catch (EndOfStreamException) when (successDrainUntil is not null) { }
        finally
        {
            deadline.Cancel();
            if (read is not null)
            {
                try
                {
                    await read;
                }
                catch { }
            }
            CryptographicOperations.ZeroMemory(ownNodeInfoPayload);
            CryptographicOperations.ZeroMemory(key);
        }
        return verified;
    }
}
