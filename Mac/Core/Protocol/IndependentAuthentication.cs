using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HwCommShare.Independent.Protocol;

namespace HwCommShare.Independent;

internal enum AuthenticationOutcome
{
    Incomplete, Verified, IdentityMismatch, Unsupported, Rejected
}
internal readonly record struct AuthenticationResult(AuthenticationOutcome Outcome, int? PeerCode);
internal static class IndependentAuthentication
{
    internal static async Task<AuthenticationResult> RunAsync(IRfcommTransport transport,
        LocalIdentity identity, IndependentBinding binding, CancellationToken cancellationToken,
        Func<AuthenticatedSessionContext, CancellationToken, Task>? continuation = null)
    {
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
        AuthenticationOutcome outcome = AuthenticationOutcome.Incomplete;
        int? peerCode = null;
        string stage = "IdentityExchange";
        byte[] key = [];
        byte[] ownNodeInfoPayload = [];
        AuthenticationFrame? pendingNodeInfo = null;
        int peerAuthVersion = 0;
        int? peerUserId = null;
        bool requiresCertificates = false;
        string? peerUdidHash = null, peerAccountHash = null, peerUuid = null, peerNetworkId = null;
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
            if (frame.Flag != 0)
                throw new NotSupportedException("Compression was not mutually negotiated.");
            byte[] plaintext = SoftBusSessionCipher.Decrypt(key, authSequence, frame.Payload);
            try
            {
                BrNodeInfoCodec.ValidatePeerNodeInfo(plaintext, binding.PeerConnDeviceId,
                    peerAuthVersion, peerUserId, requiresCertificates, peerUdidHash, peerAccountHash);
                var jsonBytes = plaintext.AsMemory();
                if (jsonBytes.Span[^1] == 0)
                    jsonBytes = jsonBytes[..^1];
                using (var nodeJson = JsonDocument.Parse(jsonBytes))
                    peerNetworkId = nodeJson.RootElement.TryGetProperty("NETWORK_ID", out var net) ? net.GetString() : null;
                nodeInfoReceived = true;
                await Write(AuthConversation.CreateCloseAck(authSequence, NextSequence()));
            }
            finally { CryptographicOperations.ZeroMemory(plaintext); }
        }
        try
        {
            await Write(new ConnectionFrame(14, NextSequence(), 3, SoftBusFrames.EncodeAuthentication(
                new AuthenticationFrame(0xFFFF0003, 1, authSequence, 0, AuthConversation.CreateIdentityPayload(identity.DeviceId, identity.SoftBusUuid)))));
            while (frames < 64)
            {
                if (crypto.Authenticated && nodeInfoReceived && closeAckReceived)
                {
                    outcome = AuthenticationOutcome.Verified;
                    if (continuation is not null)
                    {
                        if (peerUuid is null || peerNetworkId is null || ownNodeInfoPayload.Length == 0)
                            throw new InvalidDataException("Authenticated continuation context is incomplete.");
                        stage = "AuthenticatedContinuation";
                        await continuation(new AuthenticatedSessionContext(transport, identity,
                            binding.PeerConnDeviceId, peerUuid, peerNetworkId, authSequence, key, ownNodeInfoPayload,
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
                var content = inner.Payload.AsMemory();
                if (content.Length > 0 && content.Span[^1] == 0)
                    content = content[..^1];
                using var document = JsonDocument.Parse(content);
                var root = document.RootElement;
                if (packet.Kind == AuthConversationKind.DeviceIdentity)
                {
                    if (identityReceived || root.GetProperty("TECmd").GetString() != "retAuthInfo" ||
                        string.IsNullOrEmpty(root.GetProperty("TEData").GetString()))
                        throw new InvalidDataException("Invalid identity response.");
                    if (!string.Equals(root.GetProperty("TEDeviceId").GetString(), binding.PeerConnDeviceId, StringComparison.OrdinalIgnoreCase))
                    {
                        outcome = AuthenticationOutcome.IdentityMismatch;
                        break;
                    }
                    identityReceived = true;
                    peerUuid = root.GetProperty("TEData").GetString();
                    peerAuthVersion = root.TryGetProperty("authVersion", out var version) ? version.GetInt32() : 0;
                    peerUserId = root.TryGetProperty("USERID", out var user) ? user.GetInt32() : null;
                    requiresCertificates = root.TryGetProperty("IS_NEED_PACK_CERT", out var cert) && cert.GetBoolean();
                    peerUdidHash = root.TryGetProperty("UDID_SHORT_HASH", out var udidHash) ? udidHash.GetString() : null;
                    peerAccountHash = root.TryGetProperty("accountHash", out var accountHash) ? accountHash.GetString() : null;
                    if (requiresCertificates || peerAuthVersion is < 0 or > 3)
                    {
                        outcome = AuthenticationOutcome.Unsupported;
                        break;
                    }
                    await Write(AuthConversation.CreateHiChain(authSequence, NextSequence(), crypto.CreateAuthRequest()));
                    stage = "HiChainServerChallenge";
                    continue;
                }
                if (!identityReceived)
                    throw new InvalidDataException("HiChain preceded identity exchange.");
                var hasPayload = root.TryGetProperty("payload", out var payload) && payload.ValueKind == JsonValueKind.Object;
                if ((hasPayload && payload.TryGetProperty("errorCode", out var error)) || root.TryGetProperty("errorCode", out error))
                {
                    peerCode = error.GetInt32();
                    outcome = peerCode == 16387 ? AuthenticationOutcome.Unsupported : AuthenticationOutcome.Rejected;
                    break;
                }
                if (stage == "HiChainServerChallenge")
                {
                    await Write(AuthConversation.CreateHiChain(authSequence, NextSequence(), crypto.ProcessServerResponse(root)));
                    stage = "HiChainServerProof";
                }
                else if (stage == "HiChainServerProof")
                {
                    key = crypto.VerifyServerConfirm(root);
                    stage = "EncryptedNodeInfo";
                    ulong? localRadio = transport.LocalBluetoothAddress;
                    var ownInfo = BrNodeInfoCodec.CreateOwnNodeInfo(identity.DeviceId, ownBluetoothAddress: localRadio);
                    ownNodeInfoPayload = ownInfo.Payload;
                    await Write(AuthConversation.CreateEncryptedDeviceInfo(authSequence, NextSequence(),
                        SoftBusSessionCipher.Encrypt(key, authSequence, ownInfo.Payload)));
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
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && stage != "AuthenticatedContinuation")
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
        return new AuthenticationResult(outcome, peerCode);
    }
}
