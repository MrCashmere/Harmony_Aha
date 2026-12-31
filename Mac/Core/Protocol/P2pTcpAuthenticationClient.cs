using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
    public static async Task<P2pTcpClientAuthResult> RunAsync(Stream stream, LocalIdentity own, IndependentBinding binding, string expectedPeerUuid, ReadOnlyMemory<byte> ownNodeInfo, IPAddress actualAssignedLocal, IPAddress authenticatedPeerAddress, string actualLocalMac, string expectedPeerMac, CancellationToken token, Func<P2pAuthenticatedContext, CancellationToken, Task<object>>? continuation = null)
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
        int version = 0;
        int? user = null;
        string? udid = null, account = null;
        AuthenticationFrame? pendingNode = null;
        object? continued = null;
        string stage = "ClientIdentity", outcome = "P2pClientAuthenticationPending";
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
            if (!proof || node || frame.Flag != 0)
                throw new InvalidDataException("P2P server NodeInfo is out of order or uses unsupported compression.");
            byte[] plain = SoftBusSessionCipher.Decrypt(key, authSequence, frame.Payload);
            try
            {
                BrNodeInfoCodec.ValidatePeerNodeInfo(plain, binding.PeerConnDeviceId, version, user, false, udid, account);
                node = true;
            }
            finally { CryptographicOperations.ZeroMemory(plain); }
            await Send(AuthConversation.CloseAckDataType, 0, [0]);
            ownClose = true;
            events.Add(new
            {
                kind = "P2pServerNodeInfoVerified"
            });
        }
        try
        {
            await Send(AuthConversation.DeviceIdentityDataType, 1, AuthConversation.CreateIdentityPayload(own.DeviceId, own.SoftBusUuid));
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
                    var root = document.RootElement;
                    if (root.GetProperty("TECmd").GetString() != "retAuthInfo" || !string.Equals(root.GetProperty("TEDeviceId").GetString(), binding.PeerConnDeviceId, StringComparison.OrdinalIgnoreCase) || root.GetProperty("TEData").GetString() != expectedPeerUuid)
                        throw new CryptographicException("P2P server identity differs from the bound BR peer.");
                    if (root.TryGetProperty("IS_NEED_PACK_CERT", out var cert) && cert.GetBoolean())
                        throw new NotSupportedException("P2P server requires certificate validation.");
                    version = root.TryGetProperty("authVersion", out var v) ? v.GetInt32() : 0;
                    if (version is < 0 or > 3)
                        throw new NotSupportedException("Unsupported P2P server authentication version.");
                    user = root.TryGetProperty("USERID", out var u) ? u.GetInt32() : null;
                    udid = root.TryGetProperty("UDID_SHORT_HASH", out var hash) ? hash.GetString() : null;
                    account = root.TryGetProperty("accountHash", out var ah) ? ah.GetString() : null;
                    identity = true;
                    await Send(AuthConversation.HiChainDataType, 3, crypto.CreateAuthRequest());
                    stage = "ServerChallenge";
                    continue;
                }
                if (!identity)
                    throw new InvalidDataException("P2P authentication preceded the bound identity.");
                if (packet.Kind == AuthConversationKind.HiChain)
                {
                    using var document = P2pAuthJson.Parse(inner.Payload);
                    if (stage == "ServerChallenge")
                    {
                        await Send(AuthConversation.HiChainDataType, 3, crypto.ProcessServerResponse(document.RootElement));
                        ownProof = true;
                        stage = "ServerProof";
                    }
                    else if (stage == "ServerProof")
                    {
                        key = crypto.VerifyServerConfirm(document.RootElement);
                        proof = true;
                        await Send(AuthConversation.DeviceInfoDataType, 5, SoftBusSessionCipher.Encrypt(key, authSequence, ownNodeInfo.Span));
                        ownNode = true;
                        stage = "ServerNodeInfoAndClose";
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
                    stage = "ClientLinkHandshake";
                    byte[] json = JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        KEY_COMMAND_TYPE = 13,
                        KEY_MAC = actualLocalMac.ToLowerInvariant(),
                        KEY_IP = actualAssignedLocal.ToString()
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
