using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace HwCommShare.Independent;

// Optional one-session trace. Do not pass wire data, identities, addresses,
// channel numbers, ports, free text or exception messages to this delegate.
internal delegate void LinkTrace(LinkEvent kind, int? error = null);
internal enum LinkEvent
{
    RadioClosed, RadioControl, RadioOtherModule, RadioOtherAuth, RadioOtherControl,
    RadioGroupQuery, RadioGroupReply, RadioGroupIgnored, RadioEndpointQuery, RadioEndpointIgnored,
    RadioEndpointSent, RadioInterfaceQuery, RadioInterfaceSent, RadioInterfaceIgnored,
    RadioReuseQuery, RadioReuseSent, RadioReuseIgnored, RadioRelease, RadioDisconnectSent,
    ListenerBound, ListenerPublished, ListenerRetired, LinkHandshakeSent, OwnerQuerySent,
    WifiControl, WifiInterfaceQuery, WifiInterfaceSent, WifiInterfaceIgnored, WifiEndpointSent,
    WifiGroupReply, WifiReuseSent, EndpointSent, ControlLost,
    TcpAcceptStarted, TcpAccepted, TcpSourceRejected, TcpSourceMatched, TcpHeader,
    TcpOpenInvalid, TcpOpenUnsupported, TcpOpenAuthFailed, TcpSignalDecoded, TcpUserDecoded,
    TcpApprovalPending, TcpAdmissionDenied, TcpReplySent, TcpOpenTimeout, TcpEof, TcpSocketError,
    TcpInitialEof, TcpInitialError,
    ProxyReceived, ProxyBuffered, ProxyMalformed, ProxyOpen, ProxyAuthenticationFailed,
    ProxyInnerPeerMismatch, ProxyOtherSession, ProxyInvalidOpen,
    ProxyRetryConflict, ProxyRetryReplied, ProxySignalDecoded, ProxyUserDecoded, ProxyApprovalPending,
    ProxyAdmissionDenied, ProxyReplySent, ProxyUnknownChannel, ProxyKeepAlive, ProxyPartialData,
    InitialReset, InitialResetWithCode, InitialResetInvalidCode, ControlStopped, TransportStopped,
    ActivationApproved, RouteApproved, PhonePathVerified, DnsVerified, HttpsVerified,
    OriginalRestored, OtherNetworkPreserved, OriginalIdle, RecoveryCompleted,
    BluetoothBeforeGroup, PhoneRoleRequest, ClientRoleSent, PhoneInvitation, MembershipSent, CallbackReady,
    IdleInterfaceRequested, InitialInvitationInvalid, DeclinedBeforeLink,
    InvitationVersionMismatch, InvitationRoleMismatch, InvitationPeerMismatch, InvitationTargetMismatch,
    InvitationBridge, InvitationGroupInvalid, InvitationPortInvalid,
    InvitationRejected, InvitationMissingField,
    ProxySourceMismatch, ProxyNonByteSession, ProxyUnsupportedOptions, ProxyMissingField,
    ProxySignalClosed, ProxyUserClosed, ProxySignalData, ProxyUserData, DataWaitingForLink,
    ActivationWritten, SetupWritten, DeactivationWritten, CapabilityWritten, RilSupportWritten,
    RilHandshakeWritten, ModemInvalidData, ModemUnsupported, ModemStopped, ConfigurationInvalid,
    WaitingForSystemRoute, SystemRouteSelected, ServiceSource, DirectSource, SharedSource, DistinctSource,
    ResolverAnswered, DnsTimeout, DnsSocketError, DnsReplyInvalid, PhoneResolverAnswered, PhoneResolverFailed,
    PhoneResolverVerified, CheckingPhoneDns, DnsActivated, DnsChangedDuringProbe
}

// Closed set of progress signals. No peer payloads or endpoint identifiers
// cross this interface. Only the current owner of the session can subscribe.
internal enum SharingEvent
{
    ReuseAdvertised, EarlyCallback, EarlyCallbackExpired, AssociatedClientSelected,
    WifiGroup, BluetoothGroup, GroupMismatch, CheckingOwner, OwnerConfirmed, OwnerNoAddress,
    OwnerNoReply, OwnerChanged,
    EndpointAgreed, InitialConnected, InitialVerified, InitialData, InitialAccepted, InitialClosed, EndpointReused,
    WifiReuse, BluetoothReuse, WifiEndpoint, BluetoothEndpoint, BluetoothInner,
    IncomingTcp, UnsupportedDirect, UnsupportedProxy, SignalTcp, SignalBluetooth,
    Capability, ModemReady, MobileUnavailable, MobileAvailable, ActivationSent,
    ActivationAccepted, ConfigurationReceived, UserTcp, UserBluetooth
}

/// <summary>Owns one paired sharing lifetime; policy is shared across real BR and TCP application sessions.</summary>
public sealed record PairedSharingResult(bool InitialTcpDirectVerified,bool ControlInitializationObserved,int UserSessionsObserved,int TcpUserSessionsObserved,object? Control,
    IReadOnlyList<object> Events,IReadOnlyList<object> ProxyEvents,IReadOnlyList<object> P2pEvents,IReadOnlyList<object> BusinessEvents,IReadOnlyList<object> ModemEvents)
{
    public bool FullCommunicationSharingReady=>false;
    public string? FailureStage { get; init; }
    public int? PhoneResult { get; init; }
    // Initial and activation replies have different numeric namespaces,
    // even when the initial status arrives after signal admission.
    internal bool InitialBluetoothVerified { get; init; }
    internal bool InitialRefused { get; init; }
}

public sealed class PairedSharingSession
{
    private readonly AuthenticatedSessionContext br;private readonly BrSessionInbox inbox;private readonly TcpListener businessListener;private readonly int uid;
    private readonly bool requestNetwork;private readonly string? ownLinkMac;private readonly Func<bool>? linkAlive;private readonly Func<UserApplicationInfo,ISharedNetworkControl,CancellationToken,Task> handleUser;
    private readonly Action<ReadOnlyMemory<byte>>? observeUser;
    private readonly ConcurrentQueue<object> events=new();private int started;
    internal Action<SharingEvent>? Progress { get; init; }
    internal LinkTrace? Trace { get; init; }
    internal Func<OwnedP2pLinkLease, IDisposable>? RegisterLink { get; init; }
    internal string? AssociatedClientMac { get; init; }
    internal Func<System.Text.Json.JsonElement, string, IPAddress?>? CheckGroup { get; init; }
    internal TimeSpan? SignalLimit { get; init; }
    internal TimeSpan? SignalAfterClose { get; init; }
    internal bool StopOnMobileFailure { get; init; }
    internal bool BluetoothStart { get; init; }
    internal BluetoothOpening? Opening { get; init; }
    internal bool WaitForApproval { get; init; }
    public PairedSharingSession(AuthenticatedSessionContext br,BrSessionInbox inbox,TcpListener actualBusinessListener,int uid,bool requestNetwork,
        Func<UserApplicationInfo,ISharedNetworkControl,CancellationToken,Task> handleUser,string? actualLocalLinkMac=null,Func<bool>? ownedLinkAlive=null,Action<ReadOnlyMemory<byte>>? observeUser=null)
    {this.br=br;this.inbox=inbox;businessListener=actualBusinessListener;this.uid=uid;this.requestNetwork=requestNetwork;this.handleUser=handleUser;ownLinkMac=actualLocalLinkMac;linkAlive=ownedLinkAlive;this.observeUser=observeUser;}
    public async Task<PairedSharingResult> RunAsync(P2pAuthenticatedContext p2p,CancellationToken token)
    {
        if(Interlocked.Exchange(ref started,1)!=0)throw new InvalidOperationException("A paired sharing lifetime may run only once.");
        using var life=CancellationTokenSource.CreateLinkedTokenSource(token);
        SharedModemRuntime? modem=null;BrProxyApplicationService? proxy=null;P2pAuthenticatedChannel? control=null;TcpDirectBusinessService? incoming=null;TcpClient? initial=null;
        OwnedP2pLinkLease? lease=null;IDisposable? registration=null;
        byte[] appKey=BluetoothStart ? [] : RandomNumberGenerator.GetBytes(32);Task? autoReader=null;bool opened=false;object? finalControl=null;
        var transportFailure=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? failureStage = null;
        int? phoneResult = null;
        int peerDisconnected = 0;
        int controlLost = 0;
        Task? controlWatch = null;
        async Task WatchControlAsync(Task completion)
        {
            // A late group-owner response can invalidate the link while we
            // are blocked on a different socket or the initial BR reply.
            // Supervise the authenticated reader even before admission.
            await completion.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (life.IsCancellationRequested) return;
            Trace?.Invoke(LinkEvent.ControlLost);
            Interlocked.Exchange(ref controlLost, 1);
            life.Cancel();
        }
        void Disconnect()
        {
            Interlocked.Exchange(ref peerDisconnected, 1);
            life.Cancel();
        }
        Task<string?>? negotiation = null;
        try
        {
            var local=(IPEndPoint)businessListener.LocalEndpoint;
            if(p2p.PeerAddress.Equals(local.Address))throw new InvalidDataException("Invalid owned P2P address pair.");
            ReadOnlyMemory<byte> ownNode=br.OwnNodeInfo;if(ownNode.Span[^1]==0)ownNode=ownNode[..^1];using var node=System.Text.Json.JsonDocument.Parse(ownNode);
            string localNetworkId=node.RootElement.GetProperty("NETWORK_ID").GetString()??throw new InvalidDataException("Missing own LNN network ID.");
            if (Progress != null && node.RootElement.TryGetProperty("FEATURE", out var feature) &&
                (feature.GetInt64() & LocalP2pServiceProfile.EndpointReuseBit) != 0)
                Progress(SharingEvent.ReuseAdvertised);
            if (Opening != null && (!BluetoothStart || !WaitForApproval || !StopOnMobileFailure || !requestNetwork))
                throw new InvalidOperationException("An early application needs a verified mobile session.");
            modem=Opening?.Modem ?? new(br.Own.DeviceId,br.PeerDeviceId,requestNetwork,handleUser,localNetworkId,observeUser)
                { Progress = Progress, StopOnMobileFailure = StopOnMobileFailure, Trace = Trace };
            proxy = Opening?.Proxy;
            if (ownLinkMac != null && linkAlive != null)
                lease = new(p2p, ownLinkMac, linkAlive)
                {
                    PeerDisconnected = RegisterLink == null ? null : Disconnect,
                    AssociatedClientMac = AssociatedClientMac,
                    CheckGroup = CheckGroup
                };
            control=new(p2p,businessListener,uid,life.Token,lease,Progress,Trace);
            if (BluetoothStart && !WaitForApproval)
                throw new InvalidOperationException("Bluetooth open requires application admission checks.");
            Func<CancellationToken,Task>? wait = WaitForApproval ? modem.WaitForActivationAsync : null;
            BrProxyApplicationService StartProxy(SharedModemRuntime? initialOwner = null) =>
                new(inbox, br.Key, br.AuthSequence, br.Own.SoftBusUuid, br.PeerUuid, Environment.ProcessId, uid,
                    modem.CanAdmit, modem.HandleSessionAsync, life.Token, p2p.Key, p2p.AuthSequence, Progress, wait, initialOwner, Trace);
            void StartApplications()
            {
                incoming = new(businessListener, p2p, br.Own.SoftBusUuid, br.PeerUuid, Environment.ProcessId, uid,
                    modem.CanAdmit, (session, ct) => modem.HandleSessionAsync(session, ct), life.Token,
                    br.Key, br.AuthSequence, Progress, wait, Trace);
                proxy ??= StartProxy();
            }
            if (!WaitForApproval) StartApplications();
            if (lease != null) registration = RegisterLink?.Invoke(lease);
            if (registration != null) Trace?.Invoke(LinkEvent.ListenerPublished);
            // The link handshake is a one-way Wi-Fi Direct message. Endpoint
            // discovery runs in another SoftBus module and can overtake it.
            // Give the group owner a turn on that same control stream first.
            if (lease?.CheckGroup != null)
            {
                controlWatch = WatchControlAsync(control.Completion);
                await control.CheckOwnerAsync(life.Token);
            }
            // When the phone initiated the group, it owns endpoint discovery.
            // Answer only its authenticated request on the live listener.
            var endpoint = Opening == null ? await control.RequestEndpointAsync(life.Token) : null;
            if (endpoint != null) Progress?.Invoke(SharingEvent.EndpointAgreed);
            // Both transports need the live, peer-bound Wi-Fi listener for
            // callbacks. Exactly one of them opens the initial application.
            if (lease?.CheckGroup != null) lease.EnsureOwned();
            if (BluetoothStart)
            {
                life.Token.ThrowIfCancellationRequested();
                lease?.EnsureOwned();
                proxy ??= StartProxy(modem);
                await proxy.InitialOpen;
                opened = true;
                Opening?.Attach(p2p, handleUser);
                if (Opening != null) Trace?.Invoke(LinkEvent.CallbackReady);
                events.Enqueue(new { kind = "InitialBluetoothApplicationVerified" });
            }
            else
            {
                if (endpoint == null) throw new InvalidOperationException("Missing TCP endpoint.");
                initial=new TcpClient(AddressFamily.InterNetwork);initial.Client.Bind(new IPEndPoint(local.Address,0));await initial.ConnectAsync(endpoint.Address,endpoint.Port,life.Token);initial.NoDelay=true;
                Progress?.Invoke(SharingEvent.InitialConnected);
                long sequence=P2pAuthSequence.New(p2p.LocalRole);
                byte[] json=TcpDirectProtocol.CreateOpenRequest(br.Own.SoftBusUuid,SessionProbe.AutoSession,SessionProbe.AutoSession,appKey,Environment.ProcessId,uid);
                try{await P2pTcpAuthenticationServer.WriteAsync(initial.GetStream(),TcpDirectProtocol.CreateOpenFrame(p2p.Key.Span,p2p.AuthSequence,p2p.LocalRole,sequence,json),life.Token);}
                finally{CryptographicOperations.ZeroMemory(json);}
                var response=await P2pTcpAuthenticationServer.ReadAsync(initial.GetStream(),life.Token);
                int mtu=TcpDirectProtocol.ValidateOpenReply(response,p2p.Key.Span,p2p.AuthSequence,p2p.LocalRole,sequence,br.PeerUuid);opened=true;inbox.ConfirmInitialTcpDirect();
                Progress?.Invoke(SharingEvent.InitialVerified);
                events.Enqueue(new{kind="InitialDirectApplicationVerified",mtu});
                async Task ObserveAuto()
                {
                    try
                    {
                        using var session=new DirectByteSession(initial.GetStream(),new(SessionProbe.AutoSession,appKey,mtu,Environment.ProcessId,uid));
                        while (!life.IsCancellationRequested)
                        {
                            byte[] bytes = await session.ReceiveAsync(life.Token);
                            try
                            {
                                modem.ObserveInitialStatus(bytes);
                                events.Enqueue(new { kind = "InitialApplicationBytes", bytes = bytes.Length });
                            }
                            finally { CryptographicOperations.ZeroMemory(bytes); }
                        }
                    }
                    catch (EndOfStreamException)
                    {
                        Trace?.Invoke(LinkEvent.TcpInitialEof);
                        events.Enqueue(new { kind = "InitialApplicationEofObserved" });
                        modem.Handshake.InitialClosed();
                        Progress?.Invoke(SharingEvent.InitialClosed);
                    }
                    catch(OperationCanceledException)when(life.IsCancellationRequested){}
                    catch(Exception e)
                    {
                        Trace?.Invoke(LinkEvent.TcpInitialError, (e as SocketException ?? e.InnerException as SocketException)?.NativeErrorCode);
                        transportFailure.TrySetException(e);
                    }
                }
                autoReader=ObserveAuto();
            }
            // The listener backlog and bounded BR inbox hold early opens.
            // Never serve them before validating the selected initial reply.
            if (WaitForApproval && !modem.Completion.IsCompleted) StartApplications();
            var cancellation=Task.Delay(Timeout.InfiniteTimeSpan,life.Token);
            var finished = Task.WhenAny(proxy?.Completion ?? cancellation, control.Completion, incoming?.Completion ?? cancellation,
                modem.Completion, transportFailure.Task, cancellation);
            negotiation = Opening?.Decision ?? modem.Handshake.WaitAsync(life.Token, SignalLimit, SignalAfterClose);
            if (await Task.WhenAny(negotiation, finished) == negotiation)
            {
                failureStage = await negotiation;
            }
            if (failureStage is null)
            {
                var ended = await finished;
                if (ended != cancellation) await ended;
            }
        }
        catch(OperationCanceledException)when(token.IsCancellationRequested){}
        catch (OperationCanceledException) when (Progress != null && !opened && Volatile.Read(ref controlLost) == 0)
        {
            failureStage = "channel-timeout";
        }
        catch (BrProxyApplicationService.OpenRejected e) when (BluetoothStart && !opened)
        {
            failureStage = "bluetooth-rejected";
            phoneResult = e.Result;
        }
        catch (TimeoutException) when (BluetoothStart && !opened)
        {
            failureStage = "channel-timeout";
        }
        catch (TcpDirectProtocol.PeerRejectedException e) when (!opened)
        {
            failureStage = "direct-rejected";
            phoneResult = e.Code;
        }
        catch(Exception e)
        {
            Trace?.Invoke(LinkEvent.TransportStopped, (e as SocketException ?? e.InnerException as SocketException)?.NativeErrorCode);
            events.Enqueue(new{kind="SharingLifetimeStopped",reason=e.GetType().Name,errorMethod=e.TargetSite?.Name});
        }
        finally
        {
            registration?.Dispose();
            if (registration != null) Trace?.Invoke(LinkEvent.ListenerRetired);
            if(modem is not null){await modem.DisposeAsync();finalControl=modem.ControlMetadata;}
            life.Cancel();inbox.EndInitialTcpDirect();
            Opening?.CancelDecision();
            if(autoReader is not null)await autoReader;
            if (negotiation is not null)
            {
                try { failureStage ??= await negotiation; }
                catch (OperationCanceledException) when (life.IsCancellationRequested) { }
                phoneResult = modem!.Handshake.Result;
                if (StopOnMobileFailure && modem.Handshake.Result is > 0)
                {
                    failureStage = "mobile-rejected";
                }
                else if (StopOnMobileFailure && modem.ActivationRefusal is int refused)
                {
                    failureStage = "mobile-rejected";
                    phoneResult = refused;
                }
                else if (StopOnMobileFailure && modem.Configuration is { ConfigurationCandidate: false })
                {
                    failureStage = "mobile-configuration";
                    phoneResult = null;
                }
            }
            if(control is not null)await control.DisposeAsync();
            if (controlWatch != null) await controlWatch;
            if(incoming is not null)await incoming.DisposeAsync();
            if(proxy is not null)await proxy.DisposeAsync();
            initial?.Dispose();lease?.Dispose();CryptographicOperations.ZeroMemory(appKey);
        }
        if (Volatile.Read(ref peerDisconnected) != 0 && failureStage is not ("direct-rejected" or "bluetooth-rejected" or "mobile-rejected"))
        {
            failureStage = "group-closed";
            phoneResult = null;
        }
        return new(opened && !BluetoothStart,modem?.ControlInitializationObserved==true,modem?.UserSessionsObserved??0,modem?.TcpUserSessionsObserved??0,finalControl,
            events.ToArray(),proxy?.Events??[],control?.Events??[],incoming?.Events??[],modem?.Events??[])
            { FailureStage = failureStage, PhoneResult = phoneResult, InitialBluetoothVerified = opened && BluetoothStart, InitialRefused = modem?.Handshake.Result is > 0 };
    }
}
