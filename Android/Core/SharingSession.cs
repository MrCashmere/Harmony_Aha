using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace HwCommShare.Independent;

/// <summary>One user-initiated transfer. The caller owns the RF socket, live group and root lease.</summary>
public sealed class SharingSession(GoLink group, int uid, Action<string> progress,
    Func<MobilePath, CancellationToken, Task> useRoute)
{
    private int started;
    private ShareError? failure;
    private volatile bool finished;

    public async Task RunAsync(Profile profile, StreamRfcomm bluetooth, CancellationToken ct)
    {
        if (Interlocked.Exchange(ref started, 1) != 0) throw new InvalidOperationException();
        if (!group.Alive() || uid < 10000) throw new ShareError("group-lost");
        var (identity, binding) = profile.Load();
        try
        {
            using var auth = Listen(1);
            using var business = Listen(4);
            var service = LocalP2pServiceProfile.FromBoundListeners(auth, business, group.Mac);
            progress("br-auth");
            var result = await IndependentAuthentication.RunAsync(bluetooth, identity, binding, ct,
                p2pServices: service, continuation: async (br, token) =>
                {
                    try { await ContinueAsync(br, binding, auth, business, token); }
                    catch (ShareError error) { Fail(error); }
                    return finished;
                });
            if (failure is { Code: "tun-cleanup" }) throw failure;
            ct.ThrowIfCancellationRequested();
            if (failure != null) throw failure;
            if (result.GetValueOrDefault("authenticated") is not true)
                throw new ShareError("br-auth", result.GetValueOrDefault("peerErrorCode") as int?);
            if (!finished) throw new ShareError("link-ended");
        }
        finally { CryptographicOperations.ZeroMemory(binding.OwnEd25519Seed); }
    }

    private TcpListener Listen(int backlog)
    {
        var listener = new TcpListener(group.Address, 0);
        try { listener.Start(backlog); return listener; }
        catch { listener.Dispose(); throw; }
    }

    private void Fail(ShareError error) => Interlocked.CompareExchange(ref failure, error, null);

    private async Task ContinueAsync(AuthenticatedSessionContext br, IndependentBinding binding,
        TcpListener listener, TcpListener business, CancellationToken ct)
    {
        using var life = CancellationTokenSource.CreateLinkedTokenSource(ct);
        life.CancelAfter(TimeSpan.FromSeconds(90));
        using var inbox = new BrSessionInbox(br.Transport);
        using var reader = new CancellationTokenSource();
        var signal = new GoNegotiation(br, inbox, group);
        async Task WatchBr()
        {
            try { await signal.ReceiveAsync(reader.Token); }
            catch (Exception ex) when (!reader.IsCancellationRequested)
            {
                if (!life.IsCancellationRequested) Fail(ex as ShareError ?? new ShareError("br-dropped"));
                life.Cancel();
            }
        }
        Task pump = WatchBr();
        try
        {
            progress("peer-query");
            await signal.InviteAsync(((IPEndPoint)listener.LocalEndpoint).Port, life.Token);
            progress("join");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(life.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(28));
            using var client = await listener.AcceptTcpClientAsync(timeout.Token);
            IPAddress remote = ((IPEndPoint)client.Client.RemoteEndPoint!).Address;
            if (!group.IsPeer(remote)) throw new ShareError("peer-address");
            client.NoDelay = true;
            progress("p2p-auth");
            var auth = await P2pTcpAuthenticationServer.RunAsync(client.GetStream(), br.Own, binding,
                br.PeerUuid, br.OwnNodeInfo, life.Token, continuation: async (direct, token) =>
                {
                    if (!remote.Equals(direct.PeerAddress) || !group.Alive())
                    {
                        Fail(new ShareError("peer-address"));
                        return false;
                    }
                    // The authenticated TCP callback may arrive before the BR command 9.
                    try { await signal.WaitForJoinAsync(token); }
                    catch (TimeoutException) { Fail(new ShareError("join-timeout")); return false; }
                    progress("modem");
                    var shared = new PairedSharingSession(br, inbox, business, uid, true,
                        async (_, network, stop) => await OnUserSessionAsync(network, remote, life, stop),
                        group.Mac, group.Alive);
                    return await shared.RunAsync(direct, token);
                });
            if (finished || ct.IsCancellationRequested) return;
            if (life.IsCancellationRequested) throw new ShareError("link-timeout");
            if (!auth.Authenticated || !auth.LinkHandshakeReceived)
                throw new ShareError(auth.ProofFailed ? "p2p-proof" : "p2p-auth");
            if (auth.Continuation is PairedSharingResult result)
                throw new ShareError(result.FailureStage ?? "modem-ended", result.PhoneResult);
            throw new ShareError("direct-session");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            if (!finished) Fail(new ShareError(life.IsCancellationRequested ? "link-timeout" : "join-timeout"));
        }
        finally
        {
            // Do not cancel the sole BR read before requesting the normal group disconnect.
            life.Cancel();
            await signal.DisconnectAsync();
            reader.Cancel();
            inbox.Complete();
            try { await pump; } catch (Exception) when (reader.IsCancellationRequested) { }
        }
    }

    private async Task OnUserSessionAsync(ISharedNetworkControl network, IPAddress remote,
        CancellationTokenSource life, CancellationToken stop)
    {
        try
        {
            progress("data-call");
            var config = await network.WaitForConfigurationAsync(stop);
            if (!config.ConfigurationCandidate) throw new ShareError("data-call");
            var path = new MobilePath(group, remote, config.Dnses);
            progress("phone-route");
            var reply = await network.ConfigurePeerRouteAsync(group.Source(), stop);
            if (!reply.Accepted) throw new ShareError("phone-route", reply.Result);
            stop.ThrowIfCancellationRequested();
            life.CancelAfter(Timeout.InfiniteTimeSpan);
            await useRoute(path, stop);
            stop.ThrowIfCancellationRequested();
            finished = true; // A short, explicitly requested connectivity check can complete.
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error) { Fail(error as ShareError ?? new ShareError("forwarder")); }
        finally { life.Cancel(); }
    }
}

/// <summary>All incoming BR frames have exactly one reader, including when the TCP channel is up.</summary>
internal sealed class GoNegotiation(AuthenticatedSessionContext context, BrSessionInbox inbox, GoLink group)
{
    private readonly TaskCompletionSource<string> address = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly PhoneJoin joined = new();
    private long sequence = 1000, transfer;
    private volatile bool invited;
    private static readonly TimeSpan WriteLimit = TimeSpan.FromSeconds(3);

    internal Task WaitForJoinAsync(CancellationToken ct) => joined.WaitAsync(ct);

    internal async Task InviteAsync(int listenPort, CancellationToken ct)
    {
        async Task Query() => await context.Transport.WriteFrameAsync(
            WifiDirectNegotiation.CreateInterfaceRequest(context.Key.Span, context.AuthSequence,
                sequence += 2, transfer++), WriteLimit, ct);
        await Query();
        var query = new InterfaceQuery(ct);
        while (!address.Task.IsCompleted)
        {
            await Task.WhenAny(address.Task, query.NextWake);
            if (query.ShouldRepeat(address.Task.IsCompleted)) await Query();
        }
        string peer = await address.Task;
        if (!group.Alive()) throw new ShareError("group-lost");
        var request = WifiDirectGoCodec.Connect(group.Ssid, group.Password, group.Mac, peer,
            group.Address, group.Frequency, listenPort);
        invited = true;
        await SendAsync(request, ct);
    }

    private async Task SendAsync(byte[] payload, CancellationToken ct)
    {
        try
        {
            var frame = WifiDirectNegotiation.CreateControl(context.Key.Span, context.AuthSequence,
                sequence += 2, transfer++, payload);
            await context.Transport.WriteFrameAsync(frame, WriteLimit, ct);
        }
        finally { CryptographicOperations.ZeroMemory(payload); }
    }

    internal async Task DisconnectAsync()
    {
        if (!invited) return;
        using var budget = new CancellationTokenSource(WriteLimit);
        try { await SendAsync(WifiDirectGoCodec.Disconnect(group.Mac), budget.Token); }
        catch (Exception) { /* A closed radio cannot deliver the best-effort disconnect. */ }
    }

    internal async Task ReceiveAsync(CancellationToken ct)
    {
        DateTimeOffset? retryAt = context.ReferenceRetryAt;
        Task<ConnectionFrame>? read = null;
        while (!ct.IsCancellationRequested)
        {
            read ??= context.Transport.ReadSessionFrameAsync(TimeSpan.FromSeconds(12), ct);
            if (retryAt is { } when)
            {
                var left = when - DateTimeOffset.UtcNow;
                if (left > TimeSpan.Zero) await Task.WhenAny(read, Task.Delay(left, ct));
                if (DateTimeOffset.UtcNow >= when)
                {
                    await context.Transport.WriteFrameAsync(context.Control.CreateReferenceRetry(), WriteLimit, ct);
                    retryAt = null;
                }
            }
            var frame = await read;
            read = null;
            if (frame.Module == BrControl.Module)
            {
                var action = context.Control.Handle(frame);
                if (action.Response != null) await context.Transport.WriteFrameAsync(action.Response, WriteLimit, ct);
                if (action.Disposition == BrControlDisposition.ReferenceRetryRequired)
                    retryAt = DateTimeOffset.UtcNow + BrControl.ReferenceRetryDelay;
                if (action.Disposition is BrControlDisposition.CloseRequested or BrControlDisposition.Invalid or BrControlDisposition.Unsupported)
                    throw new ShareError("br-dropped");
            }
            else if (frame.Module == 13) inbox.Post(frame);
            else if (frame.Module == SoftBusFrames.DeviceAuthModule)
            {
                var inner = SoftBusFrames.DecodeAuthentication(frame.Payload);
                if (inner.DataType != WifiDirectNegotiation.ConnectionDataType || inner.Module != 15) continue;
                var plain = WifiDirectNegotiation.Decrypt(frame, context.Key.Span, context.AuthSequence);
                try { Process(plain); }
                finally { CryptographicOperations.ZeroMemory(plain); }
            }
        }
    }

    private void Process(byte[] plain)
    {
        if (plain.Length == 0) throw new InvalidDataException();
        using var doc = JsonDocument.Parse(plain.AsMemory(0, plain.Length - (plain[^1] == 0 ? 1 : 0)),
            new JsonDocumentOptions { MaxDepth = 8 });
        var msg = doc.RootElement;
        var names = new HashSet<string>();
        foreach (var entry in msg.EnumerateObject())
            if (!names.Add(entry.Name)) throw new InvalidDataException();
        switch (msg.GetProperty("KEY_COMMAND_TYPE").GetInt32())
        {
            case 31:
                var peer = WifiDirectNegotiation.ParseInterfaceResponse(plain);
                if (!GoLink.IsMac(peer.Mac) || peer.Ipv4Present || peer.Mac.Equals(group.Mac, StringComparison.OrdinalIgnoreCase))
                    throw new ShareError("peer-busy");
                if (!address.TrySetResult(peer.Mac) && address.Task.Result != peer.Mac)
                    throw new ShareError("peer-changed");
                break;
            case 9 when invited:
                var result = msg.GetProperty("KEY_RESULT").GetInt32();
                if (result != 0) throw new ShareError("join-refused", result);
                joined.Confirm();
                break;
            case 5 when invited:
                throw new ShareError("phone-ended");
        }
    }
}
