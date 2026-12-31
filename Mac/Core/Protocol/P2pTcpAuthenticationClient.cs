using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CommShare.Mac;
using HwCommShare.Independent.Protocol;
namespace HwCommShare.Independent;

public sealed record P2pTcpClientAuthResult(bool IdentityMatched, bool PeerProofVerified, bool OwnProofSent, bool OwnNodeInfoSent, bool PeerNodeInfoVerified, bool OwnCloseAckSent, bool PeerCloseAckReceived, bool LinkHandshakeWritten, string Outcome, IReadOnlyList<object> Events)
{
    public object? Continuation
    {
        get; init;
    }
    public bool Authenticated => IdentityMatched && PeerProofVerified && OwnProofSent && OwnNodeInfoSent && PeerNodeInfoVerified && OwnCloseAckSent && PeerCloseAckReceived;
}

/// <summary>Normal paired P2P/IP authentication in the actual TCP-client role; never edits the trust binding.</summary>
public static class P2pTcpAuthenticationClient
{
    public static Task<P2pTcpClientAuthResult> RunAsync(Stream stream, LocalIdentity own, IndependentBinding binding,
        string expectedPeerUuid, ReadOnlyMemory<byte> ownNodeInfo, IPAddress actualAssignedLocal, IPAddress authenticatedPeerAddress,
        string actualLocalMac, string expectedPeerMac, CancellationToken token,
        Func<P2pAuthenticatedContext, CancellationToken, Task<object>>? continuation = null)
        => RunAsync(stream, own, binding, expectedPeerUuid, ownNodeInfo, actualAssignedLocal, authenticatedPeerAddress,
            actualLocalMac, expectedPeerMac, token, continuation, null);

    internal static async Task<P2pTcpClientAuthResult> RunAsync(Stream stream, LocalIdentity own, IndependentBinding binding,
        string expectedPeerUuid, ReadOnlyMemory<byte> ownNodeInfo, IPAddress actualAssignedLocal, IPAddress authenticatedPeerAddress,
        string actualLocalMac, string expectedPeerMac, CancellationToken token,
        Func<P2pAuthenticatedContext, CancellationToken, Task<object>>? continuation, Action<AuthDetails>? observed,
        Func<CancellationToken, Task>? beforeHandshake = null)
    {
        if (binding.OwnDeviceId != own.DeviceId || expectedPeerUuid.Length != 64 || !expectedPeerUuid.All(char.IsAsciiHexDigit))
            throw new ArgumentException("Existing binding and authenticated peer UUID required.");
        TcpDirectProtocol.ValidateAddress(actualAssignedLocal);
        TcpDirectProtocol.ValidateAddress(authenticatedPeerAddress);
        if (actualAssignedLocal.Equals(authenticatedPeerAddress))
            throw new ArgumentException("Distinct actual P2P addresses required.");
        bool Mac(string value) => value.Length == 17 && value.Split(':').All(x => x.Length == 2 && x.All(char.IsAsciiHexDigit)) && (Convert.ToByte(value[..2], 16) & 1) == 0 && value != "00:00:00:00:00:00";
        if (!Mac(actualLocalMac) || !Mac(expectedPeerMac) || ownNodeInfo.IsEmpty)
            throw new ArgumentException("Actual local/peer link identity and own NodeInfo required.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        using var crypto = new HiChainPskEcV1Client(binding.OwnEd25519Seed, binding.PeerPublicKey, Encoding.UTF8.GetBytes(own.DeviceId), binding.PeerAuthId, binding.GroupId, keyLength: 32, peerUserType: binding.PeerUserType);
        long authSequence = P2pAuthSequence.New(P2pAuthRole.Client), nextOuter = 2;
        byte[] key = [];
        var events = new List<object>();
        bool identity = false, proof = false, ownProof = false, ownNode = false, node = false, ownClose = false, close = false, handshake = false;
        var peer = new PeerAuthentication(AuthLink.WiFi, observed);
        AuthenticationFrame? pendingNode = null;
        object? continued = null;
        string outcome = "P2pClientAuthenticationPending";
        async Task Send(uint type, int module, byte[] payload, int flag = 0, long? sequence = null)
        {
            try
            {
                long outer = nextOuter;
                nextOuter = checked(nextOuter + 2);
                await P2pTcpAuthenticationServer.WriteAsync(stream, new(14, outer, 3, SoftBusFrames.EncodeAuthentication(new(type, module, sequence ?? authSequence, flag, payload))), deadline.Token);
            }
            finally { CryptographicOperations.ZeroMemory(payload); }
        }
        async Task VerifyNode(AuthenticationFrame frame)
        {
            if (!proof || node)
                throw new InvalidDataException("P2P server NodeInfo is out of order.");
            peer.VerifyNode(key, frame, binding.PeerConnDeviceId);
            node = true;
            peer.Report(AuthStep.CloseAck);
            await Send(AuthConversation.CloseAckDataType, 0, [0]);
            ownClose = true;
            events.Add(new
            {
                kind = "P2pServerNodeInfoVerified"
            });
        }
        try
        {
            peer.Report(AuthStep.Identity);
            await Send(AuthConversation.DeviceIdentityDataType, 1,
                AuthConversation.CreateIdentityPayload(own.DeviceId, own.SoftBusUuid, supportInfoCompression: true));
            for (int count = 0; count < 32; count++)
            {
                var frame = await P2pTcpAuthenticationServer.ReadAsync(stream, deadline.Token);
                if (frame.Flag != 3 || !P2pAuthSequence.IsPeer(P2pAuthRole.Client, frame.Sequence))
                    throw new InvalidDataException("P2P client received the wrong TCP transport direction.");
                var packet = AuthConversation.DecodeServerFrame(frame, authSequence);
                var inner = packet.Frame;
                events.Add(new
                {
                    kind = "P2pClientAuthFrame",
                    dataType = inner.DataType,
                    inner.Module,
                    inner.Flag,
                    bytes = inner.Payload.Length
                });
                if (packet.Kind == AuthConversationKind.DeviceIdentity)
                {
                    if (identity)
                        throw new InvalidDataException("Duplicate P2P server identity.");
                    using var document = P2pAuthJson.Parse(inner.Payload);
                    peer.AcceptIdentity(document.RootElement, binding.PeerConnDeviceId, expectedPeerUuid);
                    identity = true;
                    peer.Report(AuthStep.Challenge);
                    await Send(AuthConversation.HiChainDataType, 3, crypto.CreateAuthRequest());
                    continue;
                }
                if (!identity)
                    throw new InvalidDataException("P2P authentication preceded the bound identity.");
                if (packet.Kind == AuthConversationKind.HiChain)
                {
                    using var document = P2pAuthJson.Parse(inner.Payload);
                    PeerAuthentication.CheckRejection(document.RootElement);
                    if (peer.Step == AuthStep.Challenge)
                    {
                        await Send(AuthConversation.HiChainDataType, 3, crypto.ProcessServerResponse(document.RootElement));
                        ownProof = true;
                        peer.Report(AuthStep.Proof);
                    }
                    else if (peer.Step == AuthStep.Proof)
                    {
                        key = crypto.VerifyServerConfirm(document.RootElement);
                        proof = true;
                        peer.Report(AuthStep.NodeInfo);
                        await Send(AuthConversation.DeviceInfoDataType, 5,
                            peer.EncryptNode(key, authSequence, ownNodeInfo.Span), flag: peer.Compress ? 1 : 0);
                        ownNode = true;
                        if (pendingNode is not null)
                        {
                            await VerifyNode(pendingNode);
                            pendingNode = null;
                        }
                    }
                    else
                        throw new InvalidDataException("Unexpected P2P server proof message.");
                }
                else if (packet.Kind == AuthConversationKind.EncryptedDeviceInfo)
                {
                    if (!proof)
                    {
                        if (pendingNode is not null)
                            throw new InvalidDataException("Repeated premature P2P NodeInfo.");
                        pendingNode = inner;
                    }
                    else
                        await VerifyNode(inner);
                }
                else if (packet.Kind == AuthConversationKind.CloseAck)
                {
                    if (!proof || !ownNode || close)
                        throw new InvalidDataException("Out-of-order P2P server close acknowledgement.");
                    close = true;
                }
                else
                    throw new NotSupportedException("Unsupported P2P client authentication frame.");
                if (proof && ownProof && ownNode && node && ownClose && close)
                {
                    peer.Report(AuthStep.Verified);
                    // On an incoming GO invitation only, confirm membership
                    // on the requesting BR link before sending the IP handshake.
                    if (beforeHandshake != null) await beforeHandshake(deadline.Token);
                    byte[] json = JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        KEY_COMMAND_TYPE = 13,
                        KEY_MAC = actualLocalMac.ToLowerInvariant(),
                        KEY_IP = actualAssignedLocal.ToString(),
                        // V1 ProcessAuthHandShakeRequest reads the GC-specific
                        // field when refreshing a previously proposed address.
                        KEY_GC_IP = actualAssignedLocal.ToString()
                    });
                    try
                    {
                        await Send(WifiDirectNegotiation.ConnectionDataType, 15, SoftBusSessionCipher.Encrypt(key, authSequence, json), sequence: 0);
                        handshake = true;
                    }
                    finally { CryptographicOperations.ZeroMemory(json); }
                    outcome = "P2pClientAuthenticatedAndLinkHandshakeWritten";
                    events.Add(new
                    {
                        kind = "PairedP2pClientHandshakeWritten",
                        localRole = "Client",
                        localSequenceParity = 0
                    });
                    if (continuation is not null)
                    {
                        using var context = new P2pAuthenticatedContext(stream, key, authSequence, P2pAuthRole.Client, nextOuter, authenticatedPeerAddress, expectedPeerMac.ToLowerInvariant());
                        continued = await continuation(context, token);
                    }
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && !handshake)
        {
            throw new TimeoutException("P2P authentication timed out.");
        }
        finally { CryptographicOperations.ZeroMemory(key); }
        return new(identity, proof, ownProof, ownNode, node, ownClose, close, handshake, outcome, events)
        {
            Continuation = continued
        };
    }
}
