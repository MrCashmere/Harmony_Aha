using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using HwCommShare.Independent.Protocol;

namespace HwCommShare.Independent;

internal static class DeviceManagerPairing
{
    private const string PackageName = "org.hwcommshare.independent";
    private sealed class Channel(short local, string name)
    {
        internal short Local = local;
        internal short? Remote;
        internal string Identity = DeviceManagerProtocol.NewChannelIdentity();
        internal string Name = name;
    }

    internal static async Task<IndependentBinding> RunAsync(IRfcommTransport transport, LocalIdentity identity,
        Func<CancellationToken, Task<byte[]>> enterPin, Action<string> stage, CancellationToken cancellationToken)
    {
        IndependentBinding? candidate = null;
        byte[] ownSeed = RandomNumberGenerator.GetBytes(32);
        string deviceName = WindowsDeviceInfo.ProtocolName(WindowsDeviceInfo.AdvertisedName());
        short first = (short)RandomNumberGenerator.GetInt32(1, 32766);
        var resident = new Channel(first, DeviceManagerProtocol.ResidentSession);
        var group = new Channel((short)(first + 1), HiChainPakeV1Client.GroupSession);
        long sequence = 0;
        var control = new BrControl();
        int frames = 0;
        string outcome = "ProxyHandshakePending";
        string? offeredDeviceId = null;
        int? peerError = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(180));
        Task<ConnectionFrame>? read = null;
        Task<byte[]>? pinRead = null;
        HiChainPakeV1Client? pake = null;
        JsonElement? confirmation = null;
        string? requestToken = null;
        int pakeStage = 0;
        DateTimeOffset? referenceRetryAt = null;
        DateTimeOffset? finishDrainUntil = null;
        DateTimeOffset nextKeepalive = DateTimeOffset.UtcNow.AddSeconds(15);

        void Progress(string next)
        {
            outcome = next;
            stage(next);
        }
        async Task Send(byte[] payload, int flag = 3)
        {
            sequence += 2;
            await transport.WriteFrameAsync(new ConnectionFrame(13, sequence, flag, payload),
                TimeSpan.FromSeconds(5), deadline.Token);
        }
        async Task Open(Channel channel) => await Send(DeviceManagerProtocol.CreateHandshake(channel.Local,
            channel.Identity, identity.DeviceId, PackageName, sessionName: channel.Name));
        async Task Data(Channel channel, byte[] data) => await Send(DeviceManagerProtocol.CreatePlainData(
            channel.Local, channel.Remote ?? throw new InvalidOperationException(), data));

        try
        {
            await Open(resident);
            Progress("ProxyHandshakePending");
            while (frames < 128)
            {
                read ??= transport.ReadFrameAsync(TimeSpan.FromSeconds(180), deadline.Token);
                var tick = Task.Delay(1000, deadline.Token);
                var ready = pinRead is null ? await Task.WhenAny(read, tick) : await Task.WhenAny(read, pinRead, tick);
                deadline.Token.ThrowIfCancellationRequested();
                if (pinRead is not null && ready == pinRead)
                {
                    byte[] pin = await pinRead;
                    pinRead = null;
                    try
                    {
                        var response = confirmation ?? throw new InvalidOperationException();
                        var request = response.GetProperty("REQUESTID");
                        long requestId = request.ValueKind == JsonValueKind.String
                            ? long.Parse(request.GetString()!, CultureInfo.InvariantCulture) : request.GetInt64();
                        pake = new HiChainPakeV1Client(pin, identity.DeviceId, response.GetProperty("groupId").GetString()!,
                            response.GetProperty("GROUPNAME").GetString()!, requestId, useEc: true);
                    }
                    finally { CryptographicOperations.ZeroMemory(pin); }
                    await Open(group);
                    Progress("GroupChannelHandshakePending");
                    continue;
                }
                if (ready == tick)
                {
                    if (finishDrainUntil is not null && DateTimeOffset.UtcNow >= finishDrainUntil)
                    {
                        Progress("PhoneTrustPending");
                        break;
                    }
                    if (referenceRetryAt is not null && DateTimeOffset.UtcNow >= referenceRetryAt)
                    {
                        await transport.WriteFrameAsync(control.CreateReferenceRetry(), TimeSpan.FromSeconds(5), deadline.Token);
                        referenceRetryAt = null;
                    }
                    if (DateTimeOffset.UtcNow >= nextKeepalive)
                    {
                        foreach (var channel in new[] { resident, group })
                            if (channel.Remote is short remote)
                                await Send(ProxyControl.CreateKeepalive(channel.Local, remote, channel.Identity));
                        nextKeepalive = DateTimeOffset.UtcNow.AddSeconds(15);
                    }
                    continue;
                }
                var frame = await read;
                read = null;
                frames++;
                if (frame.Module == BrControl.Module)
                {
                    var handled = control.Handle(frame);
                    if (handled.Response is not null)
                        await transport.WriteFrameAsync(handled.Response, TimeSpan.FromSeconds(5), deadline.Token);
                    if (handled.Disposition == BrControlDisposition.CloseRequested)
                    {
                        Progress("PeerRequestedClose");
                        break;
                    }
                    if (handled.Disposition == BrControlDisposition.ReferenceRetryRequired)
                    {
                        referenceRetryAt = DateTimeOffset.UtcNow + BrControl.ReferenceRetryDelay;
                    }
                    if (handled.Disposition is BrControlDisposition.Invalid or BrControlDisposition.Unsupported)
                    {
                        Progress("UnsupportedOrInvalidBrControl");
                        break;
                    }
                    continue;
                }
                if (frame.Module != 13)
                    continue;
                var packet = DeviceManagerProtocol.Parse(frame.Payload);
                Channel channelForPacket = packet.ReceiverChannelId == resident.Local ? resident
                    : packet.ReceiverChannelId == group.Local ? group
                    : throw new InvalidDataException("Unknown proxy channel.");
                if (channelForPacket.Remote is short establishedRemote)
                {
                    var handled = ProxyControl.Handle(packet, channelForPacket.Local, establishedRemote, channelForPacket.Identity);
                    if (handled.Disposition != ProxyControlDisposition.NotControl)
                    {
                        if (handled.Response is not null)
                            await Send(handled.Response);
                        if (handled.Disposition is ProxyControlDisposition.Reset or ProxyControlDisposition.Invalid)
                        {
                            Progress("ProxyChannelClosedOrInvalid");
                            break;
                        }
                        continue;
                    }
                }
                using var json = DeviceManagerProtocol.ParsePlainJson(packet);
                var root = json.RootElement;
                if (root.TryGetProperty("payload", out var payload))
                {
                    if (payload.ValueKind != JsonValueKind.Object)
                        throw new InvalidDataException("Invalid HiChain payload.");
                    if (payload.TryGetProperty("errorCode", out var error) && error.ValueKind == JsonValueKind.Number)
                    {
                        peerError = error.GetInt32();
                        Progress(error.GetInt32() == 16387 ? "UnsupportedAuthenticationVersion" : "PhoneAuthenticationError");
                        break;
                    }
                }
                if (root.TryGetProperty("ERR_CODE", out _) || root.TryGetProperty("ERROR_CODE", out _))
                {
                    Progress("ProxyRejected");
                    break;
                }
                if (channelForPacket.Remote is null)
                {
                    channelForPacket.Remote = DeviceManagerProtocol.ValidateHandshakeAck(packet,
                        channelForPacket.Local, channelForPacket.Identity);
                    if (channelForPacket == resident)
                    {
                        await Data(resident, DeviceManagerProtocol.CreatePinNegotiation(identity.DeviceId,
                            PackageName, deviceName, "5.0.5"));
                        Progress("PinNegotiationPending");
                    }
                    else
                    {
                        if (pake is null)
                            throw new InvalidOperationException();
                        await Data(group, pake.CreateJoinRequest());
                        pakeStage = 1;
                        Progress("PakeServerResponsePending");
                    }
                    continue;
                }
                if (packet.SenderChannelId != channelForPacket.Remote || packet.Type != 0)
                    throw new InvalidDataException("Unexpected channel response.");
                if (channelForPacket == group)
                {
                    if (pake is null)
                        throw new InvalidOperationException();
                    if (pakeStage == 1)
                    {
                        await Data(group, pake.ProcessServerResponse(root));
                        pakeStage = 2;
                        Progress("PakeServerProofPending");
                    }
                    else if (pakeStage == 2)
                    {
                        pake.VerifyServerConfirm(root);
                        await Data(group, pake.CreateBindExchangeRequest(ownSeed));
                        pakeStage = 3;
                        Progress("BindingSignaturePending");
                    }
                    else if (pakeStage == 3)
                    {
                        var response = confirmation ?? throw new InvalidOperationException();
                        var peer = pake.ProcessBindExchangeResponse(root, response.GetProperty("DEVICEID").GetString());
                        if (!pake.BindingVerified || !pake.PakeVerified)
                            throw new CryptographicException("Phone confirmation is incomplete.");
                        candidate = new IndependentBinding(1, IndependentBindingStore.EcSpekeProtocol,
                            response.GetProperty("groupId").GetString()!, response.GetProperty("GROUPNAME").GetString()!,
                            HiChainPakeV1Client.DeviceManagerGroupOwner, identity.DeviceId, ownSeed.ToArray(),
                            peer.OwnPublicKey, peer.PeerAuthId, peer.PeerPublicKey, peer.PeerUserType,
                            response.GetProperty("DEVICEID").GetString()!, DateTimeOffset.UtcNow);
                        IndependentBindingStore.ValidateBinding(candidate);
                        await Data(resident, JsonSerializer.SerializeToUtf8Bytes(new
                        {
                            ITF_VER = "1.1",
                            MSG_TYPE = 104,
                            REPLY = 0,
                            isFinish = true
                        }));
                        pakeStage = 4;
                        finishDrainUntil = DateTimeOffset.UtcNow.AddSeconds(3);
                        Progress("PhoneTrustPending");
                    }
                    else
                        throw new InvalidDataException("Unexpected PAKE message.");
                    continue;
                }
                if (requestToken is null)
                {
                    if (!DeviceManagerProtocol.CanRequestPinConfirmation(root, out _))
                    {
                        Progress("UnsupportedPinNegotiationResponse");
                        break;
                    }
                    var bindTypes = new List<int>();
                    if (root.TryGetProperty("bindTypeSize", out var count))
                    {
                        int size = count.GetInt32();
                        if (size < 0 || size > 1000)
                            throw new InvalidDataException("Invalid bind count.");
                        for (int i = 0; i < size; i++)
                            bindTypes.Add(root.GetProperty(i.ToString(CultureInfo.InvariantCulture)).GetInt32());
                    }
                    offeredDeviceId = root.GetProperty("LOCALDEVICEID").GetString()!;
                    requestToken = DeviceManagerProtocol.NewPinRequestToken();
                    await Data(resident, DeviceManagerProtocol.CreatePinConfirmationRequest(identity.DeviceId,
                        offeredDeviceId, PackageName, deviceName,
                        requestToken, bindTypes));
                    Progress(root.GetProperty("REPLY").GetInt32() == -20021
                        ? "RenewalConfirmationPending" : "PhoneConfirmationPending");
                    continue;
                }
                if (confirmation is null && root.GetProperty("MSG_TYPE").GetInt32() == 200)
                {
                    bool matches = root.GetProperty("TOKEN").GetString() == requestToken;
                    if (!matches || root.GetProperty("REPLY").GetInt32() != 0)
                    {
                        Progress("PhoneConfirmationRejectedOrMismatched");
                        break;
                    }
                    // The phone must confirm the same device that we asked the
                    // user to authorize. Check all fields before showing a PIN UI.
                    if (!string.Equals(root.GetProperty("DEVICEID").GetString(), offeredDeviceId, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Phone identity changed during confirmation.");
                    foreach (string key in new[] { "DEVICEID", "GROUPNAME", "groupId" })
                    {
                        string? value = root.GetProperty(key).GetString();
                        if (string.IsNullOrWhiteSpace(value) || value.Length > 512 || value.Contains('\0'))
                            throw new InvalidDataException("Invalid phone confirmation.");
                    }
                    var sequenceId = root.GetProperty("REQUESTID");
                    if (sequenceId.ValueKind == JsonValueKind.String
                        ? !long.TryParse(sequenceId.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out _)
                        : sequenceId.ValueKind != JsonValueKind.Number || !sequenceId.TryGetInt64(out _))
                        throw new InvalidDataException("Invalid confirmation sequence.");
                    confirmation = root.Clone();
                    pinRead = enterPin(deadline.Token);
                    Progress("WaitingForPin");
                }
                else if (finishDrainUntil is null)
                {
                    Progress("UnexpectedResidentMessage");
                    break;
                }
            }
        }
        catch (EndOfStreamException) when (pakeStage == 4) { }
        catch (Exception error)
        {
            candidate?.Dispose();
            if (error is OperationCanceledException && !cancellationToken.IsCancellationRequested)
                throw new TimeoutException("Pairing timed out.");
            throw;
        }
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
            if (pinRead is not null)
            {
                try
                {
                    CryptographicOperations.ZeroMemory(await pinRead);
                }
                catch { }
            }
            pake?.Dispose();
            if (pakeStage != 4 || cancellationToken.IsCancellationRequested)
                candidate?.Dispose();
            CryptographicOperations.ZeroMemory(ownSeed);
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (candidate is null || pakeStage != 4)
            throw new PairingDeclinedException(outcome, peerError);
        return candidate;
    }
}
internal sealed class PairingDeclinedException(string stage, int? peerCode) : IOException
{
    internal string Stage { get; } = stage;
    internal int? PeerCode { get; } = peerCode;
}
