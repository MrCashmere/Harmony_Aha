using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HwCommShare.Independent;

namespace CommShare.Mac;

// The negotiated password is deliberately short lived and never serialized by
// our settings, recovery record or diagnostic output.
internal sealed record Offer(string Ssid, string OwnerMac, string Bssid, string Password,
    int Frequency, IPAddress OwnerIp, IPAddress? ClientIp, int AuthPort, bool Dhcp)
{
    public override string ToString() => nameof(Offer);
}
internal static class GroupCodec
{
    private static bool Band(int mhz) => mhz == 2484 || mhz >= 2412 && mhz <= 2472 && (mhz - 2407) % 5 == 0 ||
        mhz >= 5160 && mhz <= 5885 && mhz % 5 == 0;
    internal static byte[] Request(string mac, int frequency)
    {
        if (!WifiFacts.ValidMac(mac) || frequency != 0 && !Band(frequency))
            throw new ShareException(Fault.WifiIdentity);
        var local = mac.ToLowerInvariant();
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            KEY_COMMAND_TYPE = 8,
            KEY_VERSION = 2,
            KEY_CONTENT_TYPE = 2,
            KEY_BRIDGE_SUPPORTED = false,
            KEY_ROLE = 5,
            KEY_EXPECTED_ROLE = 3,
            KEY_GO_MAC = "",
            KEY_GC_CHANNEL_LIST = frequency >= 5000 ? ((frequency - 5000) / 5).ToString(CultureInfo.InvariantCulture) : "",
            KEY_STATION_FREQUENCY = frequency,
            KEY_WIDE_BAND_SUPPORTED = false,
            KEY_SELF_WIFI_CONFIG = "",
            KEY_MAC = local,
            KEY_GC_MAC = local
        });
    }
    internal static JsonDocument Parse(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length is < 2 or > WifiDirectNegotiation.MaximumJsonBytes)
            throw new ShareException(Fault.GroupInvalid);
        if (bytes.Span[^1] == 0)
            bytes = bytes[..^1];
        return JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8, AllowDuplicateProperties = false });
    }
    internal static Offer ReadOffer(JsonElement e, string peer, string local)
    {
        if (e.GetProperty("KEY_COMMAND_TYPE").GetInt32() != 9)
            throw new ShareException(Fault.GroupInvalid);
        if (e.TryGetProperty("KEY_RESULT", out var result) && result.GetInt32() != 0)
            throw new ShareException(Fault.GroupRejected, result.GetInt32());
        return ReadGroupInfo(e, peer, local);
    }

    // P2pV1Processor::SendConnectRequestAsGo, followed by the already-GC
    // branch of ProcessConnectRequestAsGc. No new association, address,
    // authentication or initial application is started by a return request.
    internal static bool MatchesGroup(JsonElement request, Offer offer, string local, IPAddress address)
    {
        try
        {
            if (request.GetProperty("KEY_COMMAND_TYPE").GetInt32() != OwnedP2pLinkLease.Connect ||
                request.GetProperty("KEY_VERSION").GetInt32() != 2 ||
                request.GetProperty("KEY_ROLE").GetInt32() != 2 ||
                request.GetProperty("KEY_EXPECTED_ROLE").GetInt32() != 2 ||
                request.TryGetProperty("KEY_RESULT", out _) ||
                request.TryGetProperty("KEY_BRIDGE_SUPPORTED", out var bridge) && bridge.ValueKind != JsonValueKind.False ||
                request.TryGetProperty("KEY_IP", out var ip) && !ip.ValueEquals(offer.OwnerIp.ToString()))
                return false;
            var claim = ReadGroupInfo(request, offer.OwnerMac, local);
            if (!WifiFacts.Same(offer.Bssid, claim.Bssid) || claim.Ssid != offer.Ssid ||
                claim.Password != offer.Password || claim.Frequency != offer.Frequency ||
                !claim.OwnerIp.Equals(offer.OwnerIp) || claim.AuthPort != offer.AuthPort ||
                !WifiFacts.PrivateHost(address) || !WifiFacts.SameSubnet(address, offer.OwnerIp) ||
                address.Equals(offer.OwnerIp))
                return false;
            // DHCP may have given us an address different from the proposal.
            // Never apply a new proposal while the authenticated link is up.
            return offer.Dhcp
                ? claim.ClientIp == null || claim.ClientIp.Equals(address) || claim.ClientIp.Equals(offer.ClientIp)
                : !claim.Dhcp && address.Equals(offer.ClientIp) && address.Equals(claim.ClientIp);
        }
        catch (Exception e) when (e is ShareException or InvalidDataException or KeyNotFoundException or
            FormatException or InvalidOperationException or JsonException)
        {
            return false;
        }
    }

    private static Offer ReadGroupInfo(JsonElement e, string peer, string local)
    {
        string Text(string name) => e.GetProperty(name).GetString() ?? throw new InvalidDataException();
        if (e.GetProperty("KEY_CONTENT_TYPE").GetInt32() != 1 || !WifiFacts.ValidMac(peer) || !WifiFacts.ValidMac(local) ||
            WifiFacts.Same(peer, local) || !WifiFacts.Same(Text("KEY_MAC"), peer) ||
            !WifiFacts.Same(Text("KEY_GO_MAC"), peer) || !WifiFacts.Same(Text("KEY_GC_MAC"), local))
            throw new ShareException(Fault.GroupInvalid);
        var fields = Text("KEY_GROUP_CONFIG").Split('\n');
        if (fields.Length is not (4 or 5) || !WifiFacts.ValidSsid(fields[0]) || !WifiFacts.ValidMac(fields[1]) ||
            WifiFacts.Same(fields[1], local) || fields[2].Length is < 8 or > 63 || fields[2].Any(c => c < ' ' || c > '~') ||
            !int.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out int frequency) || !Band(frequency) ||
            fields.Length == 5 && fields[4] is not ("0" or "1"))
            throw new ShareException(Fault.GroupInvalid);
        IPAddress Address(string key)
        {
            string value = Text(key);
            if (!IPAddress.TryParse(value, out var ip) || ip.ToString() != value || !WifiFacts.PrivateHost(ip))
                throw new ShareException(Fault.GroupInvalid);
            return ip;
        }
        var owner = Address("KEY_GO_IP");
        // Wi-Fi Direct V1 (IsNeedDhcp): no GC IP or an explicit fifth field
        // of "1" requests DHCP. Never turn an invalid address into a fallback.
        IPAddress? client = !e.TryGetProperty("KEY_GC_IP", out var gc) || gc.ValueEquals("") ? null : Address("KEY_GC_IP");
        bool dhcp = client == null || fields.Length == 5 && fields[4] == "1";
        int port = e.GetProperty("KEY_GO_PORT").GetInt32();
        if (client != null && (!WifiFacts.SameSubnet(owner, client) || owner.Equals(client)) || port is < 1 or > 65535)
            throw new ShareException(Fault.GroupInvalid);
        return new(fields[0], peer.ToLowerInvariant(), fields[1].ToLowerInvariant(), fields[2], frequency, owner, client, port, dhcp);
    }
}

internal sealed class PhoneGroup(AuthenticatedSessionContext context, IFeedback feedback)
{
    private readonly IRfcommTransport radio = context.Transport;
    internal PhoneCallbacks Callbacks { get; } = new();
    private long seq = 1000, transfer;
    private async Task Send(byte[] json, CancellationToken token)
    {
        try
        {
            var frame = WifiDirectNegotiation.CreateControl(context.Key.Span, context.AuthSequence, seq += 2, transfer++, json);
            await radio.WriteFrameAsync(frame, TimeSpan.FromSeconds(3), token);
        }
        finally { CryptographicOperations.ZeroMemory(json); }
    }
    private Task Query(CancellationToken token) => Send(WifiDirectNegotiation.InterfaceRequest.ToArray(), token);
    internal async Task RunAsync(string localMac, int frequency, Func<Offer, BrSessionInbox, CancellationToken, Task> runStation,
        CancellationToken token, int queryLimitMs = 10000, int offerLimitMs = 30000, int repeatMs = 3000)
    {
        using var life = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var inbox = new BrSessionInbox(radio);
        Task<ConnectionFrame>? read = null;
        Task? station = null;
        bool repeated = false, requested = false, explicitlyRejected = false;
        var retry = context.ReferenceRetryAt;
        string? peer = null;
        try
        {
            feedback.Report(new(Phase.QueryGroup));
            await Query(life.Token);
            long expiry = Environment.TickCount64 + queryLimitMs;
            long repeat = Environment.TickCount64 + repeatMs;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (station?.IsCompleted == true)
                {
                    await station;
                    return;
                }
                if (station == null && Environment.TickCount64 >= expiry)
                    throw new ShareException(Fault.GroupTimeout);
                if (!requested && !repeated && Environment.TickCount64 >= repeat && read?.IsCompleted != true)
                {
                    repeated = true;
                    await Query(life.Token);
                }
                if (retry != null && DateTimeOffset.UtcNow >= retry)
                {
                    await radio.WriteFrameAsync(context.Control.CreateReferenceRetry(), TimeSpan.FromSeconds(3), life.Token);
                    retry = null;
                }
                read ??= radio.ReadFrameAsync(Timeout.InfiniteTimeSpan, life.Token);
                if (!read.IsCompleted)
                {
                    long deadline = !requested && !repeated ? Math.Min(expiry, repeat) : expiry;
                    int interval = station == null ? (int)Math.Clamp(deadline - Environment.TickCount64, 1, 250) : retry != null ? 200 : 2000;
                    using var wake = CancellationTokenSource.CreateLinkedTokenSource(life.Token);
                    var wait = Task.Delay(interval, wake.Token);
                    var next = station == null ? await Task.WhenAny(read, wait) : await Task.WhenAny(read, wait, station);
                    wake.Cancel();
                    if (next != read)
                        continue;
                }
                var frame = await read;
                read = null;
                if (frame.Module == BrControl.Module)
                {
                    var result = context.Control.Handle(frame);
                    if (result.Response != null)
                        await radio.WriteFrameAsync(result.Response, TimeSpan.FromSeconds(3), life.Token);
                    if (result.Disposition == BrControlDisposition.ReferenceRetryRequired)
                        retry = DateTimeOffset.UtcNow + BrControl.ReferenceRetryDelay;
                    if (result.Disposition is BrControlDisposition.CloseRequested or BrControlDisposition.Invalid or BrControlDisposition.Unsupported)
                        throw new ShareException(Fault.RadioLost);
                    continue;
                }
                if (frame.Module == 13)
                {
                    inbox.Post(frame);
                    continue;
                }
                if (frame.Module != SoftBusFrames.DeviceAuthModule)
                    continue;
                var inner = SoftBusFrames.DecodeAuthentication(frame.Payload);
                if (inner.DataType != WifiDirectNegotiation.ConnectionDataType)
                    continue;
                if (inner.Module == TcpDirectProtocol.ListenModule && inner.Flag == 0 && station != null)
                {
                    try
                    {
                        await Callbacks.AwaitListenerAsync(station, life.Token);
                        if (Callbacks.Reply(context, frame, seq += 2) is { } reply)
                            await radio.WriteFrameAsync(reply, TimeSpan.FromSeconds(3), life.Token);
                    }
                    catch (Exception e) when (e is InvalidDataException or CryptographicException or JsonException or
                        FormatException or KeyNotFoundException or InvalidOperationException or NotSupportedException)
                    {
                        throw new ShareException(Fault.DataChannel);
                    }
                    continue;
                }
                if (inner.Module != WifiDirectNegotiation.P2pModule)
                    continue;
                byte[] message = WifiDirectNegotiation.Decrypt(frame, context.Key.Span, context.AuthSequence);
                try
                {
                    using var doc = GroupCodec.Parse(message);
                    var root = doc.RootElement;
                    int command = root.GetProperty("KEY_COMMAND_TYPE").GetInt32();
                    if (command == 31 && !requested)
                    {
                        var response = WifiDirectNegotiation.ParseInterfaceResponse(message);
                        if (!response.MacPresent || !WifiFacts.ValidMac(response.Mac) || WifiFacts.Same(response.Mac, localMac))
                            throw new ShareException(Fault.GroupInvalid);
                        if (response.Ipv4Present)
                            throw new ShareException(Fault.GroupBusy);
                        peer = response.Mac;
                        feedback.Report(new(Phase.AskGroup));
                        await Send(GroupCodec.Request(localMac, frequency), life.Token);
                        requested = true;
                        expiry = Environment.TickCount64 + offerLimitMs;
                    }
                    else if (command == 9 && requested && station == null)
                    {
                        var offer = GroupCodec.ReadOffer(root, peer!, localMac);
                        station = runStation(offer, inbox, life.Token);
                    }
                    else if (command == OwnedP2pLinkLease.Connect && station != null)
                    {
                        await Callbacks.AwaitListenerAsync(station, life.Token);
                        if (Callbacks.ConfirmGroup(root) is { } result)
                            await Send(result, life.Token);
                    }
                    else if (command == OwnedP2pLinkLease.InterfaceQuery && station != null)
                    {
                        await Callbacks.AwaitListenerAsync(station, life.Token);
                        if (Callbacks.InterfaceReply(root) is { } reply)
                            await Send(reply, life.Token);
                    }
                    else if (command == OwnedP2pLinkLease.Reuse && station != null)
                    {
                        await Callbacks.AwaitListenerAsync(station, life.Token);
                        if (Callbacks.Reuse(root) is { } retained)
                            await Send(retained, life.Token);
                    }
                    else if (command is OwnedP2pLinkLease.Disconnect or OwnedP2pLinkLease.ForceDisconnect &&
                             requested && root.TryGetProperty("KEY_MAC", out var remote) &&
                             string.Equals(remote.GetString(), peer, StringComparison.OrdinalIgnoreCase))
                    {
                        // V1 disconnect also releases a negotiated reuse. A
                        // force-disconnect always ends the entire link.
                        if (command == OwnedP2pLinkLease.ForceDisconnect || !Callbacks.Release(root))
                            throw new ShareException(Fault.GroupClosed);
                    }
                }
                catch (ShareException e) when (e.Fault == Fault.GroupRejected) { explicitlyRejected = true; throw; }
                catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or InvalidDataException)
                {
                    throw new ShareException(Fault.GroupInvalid);
                }
                finally { CryptographicOperations.ZeroMemory(message); }
            }
        }
        catch (EndOfStreamException) { throw new ShareException(Fault.RadioLost); }
        finally
        {
            life.Cancel();
            inbox.Complete();
            if (station != null)
            {
                try
                {
                    await station;
                }
                catch { /* primary error or user cancellation wins */ }
            }
            if (requested && !explicitlyRejected)
            {
                try
                {
                    using var bounded = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    await Send(WifiDirectGoCodec.Disconnect(localMac), bounded.Token);
                }
                catch { /* local cleanup must also work without the phone */ }
            }
            if (read != null)
            {
                try
                {
                    await read;
                }
                catch { }
            }
        }
    }
}
