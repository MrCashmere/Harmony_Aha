using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HonorHardware.WiseDevice;
using HwCommShare.Independent.Protocol;

namespace HwCommShare.Independent;

public static class IndependentAuthentication
{
    private sealed class AccountMismatchException() : Exception("Peer Huawei account does not match the current local HMS account.");

    public static async Task<Dictionary<string, object?>> RunAsync(WindowsRfcommTransport transport,
        LocalIdentity identity, IndependentBinding binding, CancellationToken cancellationToken, bool probeSession = false,
        bool negotiateCapability = false, string? captureRilDirectory = null, bool initializeRil = false,
        string? captureControlDirectory = null, bool setupNetwork = false, bool setupDataCall = false, bool probeP2pInterface = false, Func<AuthenticatedSessionContext, CancellationToken, Task<object>>? continuation = null, LocalP2pServiceProfile? p2pServices = null,
        Task<LocalP2pServiceProfile?>? preparingServices = null, string? targetBluetoothAddress = null,
        string? accountProofStateDirectory = null, bool requireAccountProof = false, long? localAccountId = null,
        AccountPakeV2Options? accountPakeOptions = null)
    {
        if (continuation is not null && (probeSession || probeP2pInterface || negotiateCapability || initializeRil || setupNetwork || setupDataCall))
            throw new ArgumentException("An authenticated continuation cannot share ownership with another probe.");
        if (binding.OwnDeviceId != identity.DeviceId) throw new InvalidDataException("Binding belongs to another local identity.");
        using var crypto = new HiChainPskEcV1Client(binding.OwnEd25519Seed, binding.PeerPublicKey,
            Encoding.UTF8.GetBytes(identity.DeviceId), binding.PeerAuthId, binding.GroupId, keyLength: 32,
            peerUserType: binding.PeerUserType);
        HiChainAccountPakeV2Client? accountPake = null;
        string? accountPakeUserId = null;
        bool usingAccountPake = false;
        bool accountPakeCompleted = false;
        if (accountPakeOptions is { Enabled: true })
        {
            if (WiseDeviceAuthAdapter.TryLoadMaterial(accountPakeOptions, identity.DeviceId, out var material, out var reason) && material is not null)
            {
                accountPakeUserId = material.UserId;
                accountPake = HiChainAccountPakeV2Client.FromMaterial(material, accountPakeOptions.StaticSharedKeyMode);
                usingAccountPake = true;
            }
            else if (!accountPakeOptions.AllowFallbackToPaired)
            {
                throw new InvalidOperationException($"WiseDevice account PAKE v2 requested ({accountPakeOptions.Mode}) but material is unavailable ({reason}).");
            }
        }
        long authSequence = BitConverter.ToInt64(RandomNumberGenerator.GetBytes(8)) & 0x7FFFFFFFFFFFFFFE;
        if (authSequence == 0) authSequence = 2;
        long connectionSequence = 0;
        var events = new List<object>();
        var report = new Dictionary<string, object?>
        {
            ["authenticated"] = false, ["hiChainVerified"] = false, ["nodeInfoVerified"] = false,
            ["closeAckReceived"] = false, ["events"] = events, ["outcome"] = "IdentityExchangePending"
        };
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
            if (frame.Flag != 0) throw new NotSupportedException("Compression was not mutually negotiated.");
            byte[] plaintext = SoftBusSessionCipher.Decrypt(key, authSequence, frame.Payload);
            try
            {
                var validated = BrNodeInfoCodec.ValidatePeerNodeInfo(plaintext, binding.PeerConnDeviceId,
                    peerAuthVersion, peerUserId, requiresCertificates, peerUdidHash, peerAccountHash);
                report["peerNodeInfoFieldNames"] = validated.FieldNames;
                report["peerNetworkIdPresent"] = validated.NetworkIdPresent;
                var jsonBytes = plaintext.AsMemory();
                if (jsonBytes.Span[^1] == 0) jsonBytes = jsonBytes[..^1];
                using (var nodeJson = JsonDocument.Parse(jsonBytes))
                    peerNetworkId = nodeJson.RootElement.TryGetProperty("NETWORK_ID", out var net) ? net.GetString() : null;
                bool peerAccountPresent = peerAuthVersion >= 2 && SameAccountTrustStore.IsNonAnonymousAccountHashHex(peerAccountHash);
                report["peerAccountPresent"] = peerAccountPresent;
                if (accountProofStateDirectory is not null && targetBluetoothAddress is not null)
                {
                    byte[]? peerProof = null;
                    byte[]? expected = null;
                    try
                    {
                        if (peerAccountPresent)
                        {
                            peerProof = SameAccountTrustStore.ComputeTagFromAccountHashHex(
                                peerAccountHash!, identity.DeviceId, binding.PeerConnDeviceId, targetBluetoothAddress);
                            SameAccountTrustStore.WriteVerifiedPeerProof(accountProofStateDirectory, peerProof);
                        }
                        else
                        {
                            SameAccountTrustStore.ClearVerifiedPeerProof(accountProofStateDirectory);
                        }
                        if (requireAccountProof)
                        {
                            expected = SameAccountTrustStore.ReadExpectedProof(accountProofStateDirectory);
                            bool matched = peerProof is not null && expected is not null &&
                                SameAccountTrustStore.Matches(peerProof, expected);
                            report["accountMatched"] = matched;
                            if (!matched) throw new AccountMismatchException();
                        }
                    }
                    finally
                    {
                        if (peerProof is not null) CryptographicOperations.ZeroMemory(peerProof);
                        if (expected is not null) CryptographicOperations.ZeroMemory(expected);
                    }
                }
                else if (requireAccountProof)
                {
                    report["accountMatched"] = false;
                    throw new AccountMismatchException();
                }
                nodeInfoReceived = true;
                report["nodeInfoVerified"] = true;
                await Write(AuthConversation.CreateCloseAck(authSequence, NextSequence()));
                report["closeAckSent"] = true;
            }
            finally { CryptographicOperations.ZeroMemory(plaintext); }
        }
        try
        {
            await Write(new ConnectionFrame(14, NextSequence(), 3, SoftBusFrames.EncodeAuthentication(
                new AuthenticationFrame(0xFFFF0003, 1, authSequence, 0, AuthConversation.CreateIdentityPayload(identity.DeviceId,identity.SoftBusUuid)))));
            while (events.Count < 64)
            {
                if ((crypto.Authenticated || accountPakeCompleted) && nodeInfoReceived && closeAckReceived)
                {
                    report["authenticated"] = true;
                    report["authenticatedAuthForm"] = accountPakeCompleted ? 1 : 0;
                    report["outcome"] = "IndependentSoftBusAuthenticationCompleted";
                    if (continuation is not null)
                    {
                        if (peerUuid is null || peerNetworkId is null || ownNodeInfoPayload.Length == 0)
                            throw new InvalidDataException("Authenticated continuation context is incomplete.");
                        stage = "AuthenticatedContinuation";
                        report["continuation"] = await continuation(new AuthenticatedSessionContext(transport, identity,
                            binding.PeerConnDeviceId, peerUuid, peerNetworkId, authSequence, key, ownNodeInfoPayload,
                            control, referenceRetryAt), cancellationToken);
                        break;
                    }
                    if (probeP2pInterface)
                    {
                        stage = "P2pInterfaceProbe";
                        var probe = await WifiDirectInterfaceProbe.RunAsync(transport, key, authSequence, control,
                            referenceRetryAt, cancellationToken, captureControlDirectory);
                        report["p2pProbe"] = probe;
                        report["p2pProbeSucceeded"] = probe.Success;
                        break;
                    }
                    if (probeSession)
                    {
                        if (peerUuid is null || peerNetworkId is null) throw new InvalidDataException("Peer session identity is incomplete.");
                        // Authentication owns no outstanding reader here. The probe takes over this same authenticated connection.
                        stage = "SessionProbe";
                        var probe = await SessionProbe.RunAsync(transport, identity.DeviceId, identity.SoftBusUuid,
                            binding.PeerConnDeviceId, peerUuid, peerNetworkId, authSequence, key, cancellationToken, connectionControl: control, pendingReferenceRetryAt: referenceRetryAt,
                            negotiateCapability: negotiateCapability, captureRilDirectory: captureRilDirectory, initializeRil: initializeRil,
                            captureControlDirectory: captureControlDirectory, setupNetwork: setupNetwork, setupDataCall: setupDataCall);
                        report["sessionProbe"] = probe;
                        report["sessionProbeSucceeded"] = probe.Success;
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
                        if (successDrainUntil is not null && DateTimeOffset.UtcNow >= successDrainUntil) break;
                        if (referenceRetryAt is not null && DateTimeOffset.UtcNow >= referenceRetryAt)
                        {
                            await Write(control.CreateReferenceRetry());
                            referenceRetryAt = null;
                        }
                        continue;
                    }
                }
                var outer = await read; read = null;
                var entry = new Dictionary<string, object?> { ["module"] = outer.Module, ["bytes"] = outer.Payload.Length };
                events.Add(entry);
                if (outer.Module == BrControl.Module)
                {
                    var handled = control.Handle(outer);
                    entry["controlDisposition"] = handled.Disposition.ToString();
                    if (handled.Response is not null) await Write(handled.Response);
                    if (handled.Disposition == BrControlDisposition.ReferenceRetryRequired)
                        referenceRetryAt = DateTimeOffset.UtcNow + BrControl.ReferenceRetryDelay;
                    if (handled.Disposition is BrControlDisposition.Invalid or BrControlDisposition.Unsupported or BrControlDisposition.CloseRequested)
                    {
                        if (successDrainUntil is null) report["outcome"] = "BrControlStoppedAuthentication";
                        break;
                    }
                    continue;
                }
                if (outer.Module != 14) continue;
                var inner = SoftBusFrames.DecodeAuthentication(outer.Payload);
                entry["sequenceMatches"] = inner.Sequence == authSequence;
                if (inner.Sequence != authSequence) continue;
                var packet = AuthConversation.DecodeServerFrame(outer, authSequence);
                entry["kind"] = packet.Kind.ToString();
                entry["sha256"] = Program.Hash(inner.Payload);
                if (packet.Kind == AuthConversationKind.EncryptedDeviceInfo)
                {
                    if (key.Length == 0)
                    {
                        if (pendingNodeInfo is not null) throw new InvalidDataException("Multiple premature NodeInfo packets.");
                        pendingNodeInfo = inner;
                    }
                    else await VerifyNodeInfo(inner);
                    continue;
                }
                if (packet.Kind == AuthConversationKind.CloseAck)
                {
                    closeAckReceived = true; report["closeAckReceived"] = true; continue;
                }
                if (packet.Kind is not (AuthConversationKind.DeviceIdentity or AuthConversationKind.HiChain))
                    throw new InvalidDataException("Unsupported authentication packet.");
                var content = inner.Payload.AsMemory();
                if (content.Length > 0 && content.Span[^1] == 0) content = content[..^1];
                using var document = JsonDocument.Parse(content);
                var root = document.RootElement;
                entry["jsonFieldNames"] = root.EnumerateObject().Select(property => property.Name).ToArray();
                if (root.TryGetProperty("data", out var dataElement) && dataElement.ValueKind == JsonValueKind.Object)
                {
                    entry["dataFieldNames"] = dataElement.EnumerateObject().Select(property => property.Name).ToArray();
                }
                if (packet.Kind == AuthConversationKind.DeviceIdentity)
                {
                    if (identityReceived || root.GetProperty("TECmd").GetString() != "retAuthInfo" ||
                        string.IsNullOrEmpty(root.GetProperty("TEData").GetString()))
                        throw new InvalidDataException("Invalid identity response.");
                    if (!string.Equals(root.GetProperty("TEDeviceId").GetString(), binding.PeerConnDeviceId, StringComparison.OrdinalIgnoreCase))
                    {
                        report["outcome"] = "PeerIdentityMismatch";
                        break;
                    }
                    identityReceived = true;
                    peerUuid = root.GetProperty("TEData").GetString();
                    peerAuthVersion = root.TryGetProperty("authVersion", out var version) ? version.GetInt32() : 0;
                    peerUserId = root.TryGetProperty("USERID", out var user) ? user.GetInt32() : null;
                    requiresCertificates = root.TryGetProperty("IS_NEED_PACK_CERT", out var cert) && cert.GetBoolean();
                    peerUdidHash = root.TryGetProperty("UDID_SHORT_HASH", out var udidHash) ? udidHash.GetString() : null;
                    peerAccountHash = root.TryGetProperty("accountHash", out var accountHash) ? accountHash.GetString() : null;
                    if (accountPakeUserId is not null && peerAccountHash is not null)
                    {
                        string expectedAccountHash = Convert.ToHexString(
                            SHA256.HashData(Encoding.UTF8.GetBytes(accountPakeUserId))).ToLowerInvariant();
                        report["peerAccountHashMatchesAccountPakeUserId"] =
                            string.Equals(peerAccountHash, expectedAccountHash, StringComparison.OrdinalIgnoreCase);
                    }
                    report["peerAuthVersion"] = peerAuthVersion;
                    report["peerRequiresCertificates"] = requiresCertificates;
                    report["pairedPeerIdentityMatches"] = true;
                    if (usingAccountPake && accountPake is not null)
                    {
                        report["accountPakeAttempted"] = true;
                        report["accountPakeStaticMode"] = accountPakeOptions!.StaticSharedKeyMode.ToString();
                        string? altGroup = accountPakeOptions.AllowFallbackToPaired ? binding.GroupId : null;
                        await Write(AuthConversation.CreateHiChain(authSequence, NextSequence(),
                            WiseDeviceAuthAdapter.EncodeTransmitMessage(accountPake.CreateInitialMessage(), isDeviceLevel: true, alternativeGroupId: altGroup)));
                        stage = "AccountPakeServerStepOne";
                        report["outcome"] = "AccountPakeStepOnePending";
                    }
                    else
                    {
                        await Write(AuthConversation.CreateHiChain(authSequence, NextSequence(), crypto.CreateAuthRequest()));
                        stage = "HiChainServerChallenge";
                        report["outcome"] = "HiChainProofPending";
                    }
                    continue;
                }
                if (!identityReceived) throw new InvalidDataException("HiChain preceded identity exchange.");
                if (root.TryGetProperty("message", out var number)) entry["message"] = number.GetInt32();
                if (root.TryGetProperty("authForm", out var form)) entry["authForm"] = form.GetInt32();
                if (root.TryGetProperty("step", out var stepElem) && stepElem.ValueKind == JsonValueKind.Number && stepElem.TryGetInt32(out int stepVal))
                    entry["step"] = stepVal;
                if (usingAccountPake && accountPake is not null)
                {
                    if (WiseDeviceAuthAdapter.IsAccountPakePeerRejection(root, out int? pakeErr, out int? pakeStep, out int? pakeGroupErr))
                    {
                        report["accountPakeAccepted"] = false;
                        report["accountPakeRejectErrorCode"] = pakeErr;
                        report["accountPakeRejectStep"] = pakeStep;
                        report["accountPakeRejectGroupErrorMsg"] = pakeGroupErr;
                        accountPake.Dispose();
                        accountPake = null;
                        usingAccountPake = false;
                        if (accountPakeOptions is { AllowFallbackToPaired: true })
                        {
                            report["accountPakeFallbackToPaired"] = true;
                            await Write(AuthConversation.CreateHiChain(authSequence, NextSequence(), crypto.CreateAuthRequest()));
                            stage = "HiChainServerChallenge";
                            report["outcome"] = "HiChainProofPending";
                            continue;
                        }
                        report["peerErrorCode"] = pakeErr ?? pakeGroupErr ?? pakeStep;
                        report["outcome"] = "PhoneRejectedAccountPakeV2";
                        break;
                    }
                    if (stage == "AccountPakeServerStepOne")
                    {
                        var stepTwoMsg = accountPake.ProcessServerStepOne(root);
                        await Write(AuthConversation.CreateHiChain(authSequence, NextSequence(),
                            WiseDeviceAuthAdapter.EncodeTransmitMessage(stepTwoMsg, isDeviceLevel: false)));
                        stage = "AccountPakeServerStepTwo";
                        continue;
                    }
                    if (stage == "AccountPakeServerStepTwo")
                    {
                        var pakeResult = accountPake.ProcessServerStepTwo(root);
                        key = pakeResult.SessionKey;
                        accountPakeCompleted = true;
                        report["accountPakeAccepted"] = true;
                        report["hiChainVerified"] = true;
                        report["sessionKeyLength"] = key.Length;
                        stage = "EncryptedNodeInfo";
                        ulong? localRadio = transport.LocalBluetoothAddress;
                        report["localRadioAddressAvailable"] = localRadio.HasValue;
                        if (preparingServices is not null)
                            p2pServices = await preparingServices.WaitAsync(deadline.Token);
                        var ownInfo = BrNodeInfoCodec.CreateOwnNodeInfo(identity.DeviceId, ownBluetoothAddress: localRadio, p2pServices: p2pServices, accountId: localAccountId);
                        ownNodeInfoPayload = ownInfo.Payload;
                        await Write(AuthConversation.CreateEncryptedDeviceInfo(authSequence, NextSequence(),
                            SoftBusSessionCipher.Encrypt(key, authSequence, ownInfo.Payload)));
                        report["ownNodeInfoSent"] = true;
                        if (pendingNodeInfo is not null)
                        {
                            await VerifyNodeInfo(pendingNodeInfo);
                            pendingNodeInfo = null;
                        }
                        continue;
                    }
                    throw new InvalidDataException("Unexpected account PAKE v2 stage.");
                }
                var hasPayload = root.TryGetProperty("payload", out var payload) && payload.ValueKind == JsonValueKind.Object;
                if ((hasPayload && payload.TryGetProperty("errorCode", out var error)) || root.TryGetProperty("errorCode", out error))
                {
                    report["peerErrorCode"] = error.GetInt32();
                    report["outcome"] = error.GetInt32() == 16387 ? "UnsupportedPeerValidationRequirement" : "PhoneRejectedReauthentication";
                    break;
                }
                if (hasPayload)
                {
                    entry["payloadFields"] = payload.EnumerateObject().Select(property => property.Name).ToArray();
                    if (payload.TryGetProperty("version", out var version)) entry["protocolVersion"] = version.Clone();
                }
                if (stage == "HiChainServerChallenge")
                {
                    await Write(AuthConversation.CreateHiChain(authSequence, NextSequence(), crypto.ProcessServerResponse(root)));
                    stage = "HiChainServerProof";
                }
                else if (stage == "HiChainServerProof")
                {
                    key = crypto.VerifyServerConfirm(root);
                    report["hiChainVerified"] = true;
                    report["sessionKeyLength"] = key.Length;
                    stage = "EncryptedNodeInfo";
                    ulong? localRadio = transport.LocalBluetoothAddress;
                    report["localRadioAddressAvailable"] = localRadio.HasValue;
                    // Only NodeInfo needs the actual listening endpoints. Do not
                    // serialize the identity/challenge round trips behind Wi-Fi.
                    if (preparingServices is not null)
                        p2pServices = await preparingServices.WaitAsync(deadline.Token);
                    var ownInfo = BrNodeInfoCodec.CreateOwnNodeInfo(identity.DeviceId, ownBluetoothAddress: localRadio, p2pServices: p2pServices, accountId: localAccountId);
                    ownNodeInfoPayload = ownInfo.Payload;
                    await Write(AuthConversation.CreateEncryptedDeviceInfo(authSequence, NextSequence(),
                        SoftBusSessionCipher.Encrypt(key, authSequence, ownInfo.Payload)));
                    report["ownNodeInfoSent"] = true;
                    if (pendingNodeInfo is not null)
                    {
                        await VerifyNodeInfo(pendingNodeInfo);
                        pendingNodeInfo = null;
                    }
                }
                else throw new InvalidDataException("Unexpected HiChain message.");
            }
        }
        catch (AccountMismatchException) { report["outcome"] = "PeerAccountMismatch"; report["authenticated"] = false; }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { report["outcome"] = stage == "AuthenticatedContinuation" ? "ContinuationDeadline" : "AuthenticationDeadline"; }
        catch (TimeoutException) { report["outcome"] = stage == "AuthenticatedContinuation" ? "ContinuationDeadline" : "AuthenticationDeadline"; }
        catch (EndOfStreamException) { if (successDrainUntil is null) report["outcome"] = "PeerClosed"; }
        catch (Exception exception) when (exception is InvalidDataException or CryptographicException or JsonException or
            KeyNotFoundException or FormatException or InvalidOperationException or NotSupportedException)
        {
            report["outcome"] = stage == "AuthenticatedContinuation" ? "AuthenticatedContinuationFailed" : exception is NotSupportedException ? "UnsupportedPeerValidationRequirement" : "AuthenticationValidationFailed";
            report["errorType"] = exception.GetType().Name;
        }
        finally
        {
            deadline.Cancel();
            if (read is not null) { try { await read; } catch { } }
            accountPake?.Dispose();
            CryptographicOperations.ZeroMemory(key);
        }
        report["lastStage"] = stage;
        return report;
    }
}
