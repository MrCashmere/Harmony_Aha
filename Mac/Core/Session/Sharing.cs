using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using HwCommShare.Independent;

namespace CommShare.Mac;

internal sealed class CellularSession(InternetCheck check, IFeedback ui)
{
    private readonly SemaphoreSlim refresh = new(0, 1);
    private int requestDns;
    internal void Recheck(bool phoneDns = false)
    {
        if (phoneDns)
            Interlocked.Exchange(ref requestDns, 1);
        try
        {
            refresh.Release();
        }
        catch (SemaphoreFullException) { }
    }

    internal async Task RunAsync(StationLink link, ISharedNetworkControl network, CancellationToken token,
        ChannelProgress? progress = null)
    {
        if (progress == null) ui.Report(new(Phase.RequestMobile));
        else progress.Mobile(Phase.RequestMobile);
        DataCallSetup.Response config;
        try
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
            wait.CancelAfter(TimeSpan.FromSeconds(45));
            config = await network.WaitForConfigurationAsync(wait.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw progress?.Timeout() ?? new ShareException(Fault.MobileTimeout);
        }
        if (!config.ConfigurationCandidate)
            throw progress?.Failure(Fault.MobileConfiguration) ?? new ShareException(Fault.MobileConfiguration);
        if (progress == null) ui.Report(new(Phase.AuthorizeRoute));
        else progress.Mobile(Phase.AuthorizeRoute);
        var source = await link.SelectSourceAsync(token);
        try
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
            wait.CancelAfter(TimeSpan.FromSeconds(15));
            var reply = await network.ConfigurePeerRouteAsync(source, wait.Token);
            if (!reply.Accepted)
                throw progress?.Failure(Fault.RouteDenied, reply.Result, RefusalSource.Route) ?? new ShareException(Fault.RouteDenied, reply.Result);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw progress?.Timeout() ?? new ShareException(Fault.RouteTimeout);
        }

        ui.Report(new(Phase.ConfigureRoute));
        await link.ConfigureAsync(config, token);
        await MonitorAsync(link, token);
    }

    private async Task MonitorAsync(StationLink link, CancellationToken token)
    {
        bool first = true;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (first)
                ui.Report(new(Phase.VerifyInternet));
            first = false;
            Fault outcome;
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                limit.CancelAfter(TimeSpan.FromSeconds(32));
                outcome = await check.VerifyAsync(link, limit.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { outcome = Fault.Https; }
            token.ThrowIfCancellationRequested();
            bool canUsePhoneDns = outcome == Fault.Dns && await link.CanUsePhoneDnsAsync(token);
            ui.Report(outcome == Fault.None ? new(Phase.Online) : new(Phase.LinkOnly, outcome, CanUsePhoneDns: canUsePhoneDns));
            long until = Environment.TickCount64 + (outcome == Fault.None ? 120000 : 30000);
            long nextPath = 0;
            while (Environment.TickCount64 < until)
            {
                token.ThrowIfCancellationRequested();
                if (Environment.TickCount64 >= nextPath)
                {
                    await link.ConfirmPathAsync(IPAddress.Parse("1.1.1.1"), token);
                    nextPath = Environment.TickCount64 + 5000;
                }
                ui.Traffic(link.Counters());
                if (await refresh.WaitAsync(1000, token))
                {
                    if (Interlocked.Exchange(ref requestDns, 0) != 0 && canUsePhoneDns)
                    {
                        ui.Report(new(Phase.ConfigureRoute));
                        await link.UsePhoneDnsAsync(token);
                    }
                    first = true;
                    break;
                }
            }
        }
    }
}

internal sealed class LinkSession(int uid, CellularSession cellular, IFeedback ui, PhoneGroup? group = null)
{
    internal async Task RunAsync(PairProfile profile, AuthenticatedSessionContext br,
        BrSessionInbox inbox, StationLink link, CancellationToken token)
    {
        var offer = link.Offer;
        ui.Report(new(Phase.LinkAuthentication));
        using var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        using (var connect = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            connect.CancelAfter(TimeSpan.FromSeconds(18));
            try
            {
                client.Client.Bind(new IPEndPoint(link.ControlAddress, 0));
                await client.ConnectAsync(offer.OwnerIp, offer.AuthPort, connect.Token);
            }
            catch (SocketException e) when (e.SocketErrorCode is SocketError.AccessDenied or SocketError.HostUnreachable or SocketError.NetworkUnreachable)
            {
                throw new ShareException(Fault.LocalNetwork);
            }
            catch (Exception e) when (!token.IsCancellationRequested && e is SocketException or OperationCanceledException)
            {
                throw new ShareException(Fault.TcpUnreachable);
            }
        }
        await link.RequireOwnedAsync(token);
        if (client.Client.LocalEndPoint is not IPEndPoint local || !local.Address.Equals(link.ControlAddress))
            throw new ShareException(Fault.AddressLost);

        using var business = new TcpListener(local.Address, 0);
        business.Start(4);
        var services = LocalP2pServiceProfile.FromClientConnection(client, business, link.NegotiatedMac);
        ReadOnlyMemory<byte> original = br.OwnNodeInfo;
        if (original.Span[^1] == 0)
            original = original[..^1];
        using var node = JsonDocument.Parse(original);
        string networkId = node.RootElement.GetProperty("NETWORK_ID").GetString() ?? throw new ShareException(Fault.Authentication);
        var ownInfo = BrNodeInfoCodec.CreateOwnNodeInfo(profile.Identity.DeviceId, ownNetworkId: networkId,
            ownBluetoothAddress: br.Transport.LocalBluetoothAddress, p2pServices: services,
            supportInfoCompression: true, preparedClientMac: link.NegotiatedMac);
        try
        {
            bool continued = false;
            var result = await P2pTcpAuthenticationClient.RunAsync(client.GetStream(), profile.Identity, profile.Binding, br.PeerUuid,
                ownInfo.Payload, local.Address, offer.OwnerIp, link.NegotiatedMac, offer.OwnerMac, token, async (authenticated, ct) =>
                {
                    continued = true;
                    return await RunBusinessAsync(br, inbox, business, authenticated, link, ct);
                }, details =>
                {
                    if (details.Step == AuthStep.Verified)
                        group?.Callbacks.ExpectListener();
                    ui.Report(new(Phase.LinkAuthentication, Auth: details));
                });
            token.ThrowIfCancellationRequested();
            if (!continued || !result.Authenticated || !result.LinkHandshakeWritten)
                throw new ShareException(Fault.LinkAuthentication);
        }
        finally { CryptographicOperations.ZeroMemory(ownInfo.Payload); }
    }

    internal async Task<PairedSharingResult> RunBusinessAsync(AuthenticatedSessionContext br, BrSessionInbox inbox,
        TcpListener business, P2pAuthenticatedContext p2p, StationLink link, CancellationToken token)
    {
        await link.RequireOwnedAsync(token);
        var progress = new ChannelProgress(ui);
        progress.Start();
        using var life = CancellationTokenSource.CreateLinkedTokenSource(token);
        life.CancelAfter(TimeSpan.FromSeconds(60));
        int started = 0;
        Exception? failure = null;
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sharing = new PairedSharingSession(br, inbox, business, uid, true, async (_, network, ct) =>
        {
            try
            {
                if (Interlocked.Exchange(ref started, 1) != 0)
                    throw new ShareException(Fault.DataChannel);
                life.CancelAfter(Timeout.InfiniteTimeSpan);
                await cellular.RunAsync(link, network, ct, progress);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception e) { failure = e; }
            finally { ended.TrySetResult(); }
        }, actualLocalLinkMac: link.NegotiatedMac, ownedLinkAlive: link.OwnsControlAddress)
        {
            SignalLimit = ChannelProgress.SignalLimit,
            SignalAfterClose = ChannelProgress.AfterClose,
            Progress = progress.Record,
            StopOnMobileFailure = true,
            WaitForApproval = true,
            RegisterLink = group == null ? null : lease =>
                group.Callbacks.Register(lease, link, business, uid, progress, life.Token)
        };
        var sharingTask = sharing.RunAsync(p2p, life.Token);
        if (await Task.WhenAny(sharingTask, ended.Task) == ended.Task)
            life.Cancel();
        var result = await sharingTask;
        token.ThrowIfCancellationRequested();
        if (failure != null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        if (result.FailureStage == "direct-rejected")
            throw progress.Failure(Fault.MobileDeclined, result.PhoneResult, RefusalSource.DirectOpen);
        if (result.FailureStage == "mobile-rejected")
            throw progress.Failure(Fault.MobileDeclined, result.PhoneResult,
                result.InitialRefused ? RefusalSource.Initial : RefusalSource.Activation);
        if (result.FailureStage == "group-closed")
            throw progress.Failure(Fault.GroupClosed);
        if (result.FailureStage == "mobile-configuration")
            throw progress.Failure(Fault.MobileConfiguration);
        if (result.FailureStage is "mobile-timeout" or "channel-timeout" || started == 0 && life.IsCancellationRequested)
            throw progress.Timeout();
        // A healthy session stays here until the user cancels. An independent
        // completion means that one of the required transports has gone away.
        if (result.InitialTcpDirectVerified && started == 1)
            throw new ShareException(Fault.LinkLost);
        throw progress.Failure(Fault.DataChannel);
    }
}
