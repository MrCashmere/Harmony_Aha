using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace HwCommShare.Independent;

public sealed record UserApplicationInfo(string SessionName,int Mtu,ApplicationTransport Transport);
/// <summary>One control actor for authenticated signal and user messages; kernel IP traffic is not put in these messages.</summary>
public sealed class SharedModemRuntime : IAsyncDisposable, ISharedNetworkControl
{
    private abstract record LocalCommand;
    private sealed record RouteRequest(AssignedSharingSource Source,TaskCompletionSource<PeerRouteConfiguration.Reply> Done):LocalCommand;
    private sealed record UserControl(IApplicationByteSession Session,byte[] Payload,TaskCompletionSource Done):LocalCommand;
    private readonly Channel<LocalCommand> commands=Channel.CreateBounded<LocalCommand>(new BoundedChannelOptions(16){SingleReader=true,SingleWriter=false});
    private RouteRequest? routeRequest;private readonly ModemControlState state;
    private readonly Func<UserApplicationInfo,ISharedNetworkControl,CancellationToken,Task> userHandler;private readonly Action<ReadOnlyMemory<byte>>? observeUser;
    private readonly object ownership=new();private readonly Dictionary<long,Task> running=new();private readonly CancellationTokenSource stop=new();
    private readonly TaskCompletionSource completed=new(TaskCreationOptions.RunContinuationsAsynchronously);private readonly ConcurrentQueue<object> events=new();
    private readonly TaskCompletionSource<DataCallSetup.Response> configurationReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource activationFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal MobileHandshake Handshake { get; } = new();
    internal Action<SharingEvent>? Progress { get; init; }
    internal bool StopOnMobileFailure { get; init; }
    // On a phone-led return, the phone first authorizes the BR activation
    // and then negotiates its data lane. Both proofs are required for user.
    internal Task? UserLinkReady { get; init; }
    internal LinkTrace? Trace { get; init; }
    private bool activationAttempted;
    internal int? ActivationRefusal => state.ActivationRefusal;
    private bool stopping,userActive;private long nextId;private int initialized,proofObserved,userObserved,tcpUserObserved,userMessages;
    public SharedModemRuntime(string ownDeviceId,string peerDeviceId,bool requestNetwork,Func<UserApplicationInfo,ISharedNetworkControl,CancellationToken,Task> userHandler,string? localNetworkId=null,Action<ReadOnlyMemory<byte>>? observeUser=null)
    {state=new(ownDeviceId,peerDeviceId,requestNetwork,localNetworkId);this.userHandler=userHandler;this.observeUser=observeUser;}
    public Task Completion=>completed.Task;public bool IsControlInitialized=>Volatile.Read(ref initialized)==1;
    public bool ControlInitializationObserved=>Volatile.Read(ref proofObserved)==1;
    public int UserSessionsObserved=>Volatile.Read(ref userObserved);public int TcpUserSessionsObserved=>Volatile.Read(ref tcpUserObserved);
    public int UserControlMessagesReceived=>Volatile.Read(ref userMessages);
    [JsonIgnore]public DataCallSetup.Response? Configuration=>state.Configuration;
    // The parser can populate state.Configuration before the control reader
    // has delivered its progress event. All readers, including late ones,
    // must observe the same publication point before starting a route.
    public Task<DataCallSetup.Response> WaitForConfigurationAsync(CancellationToken token) =>
        configurationReady.Task.WaitAsync(token);
    public object ControlMetadata=>state.Metadata();public IReadOnlyList<object> Events=>events.ToArray();
    public bool CanAdmit(string name)
    {
        lock (ownership)
            return !stopping && !completed.Task.IsCompleted &&
                (name == SessionProbe.SignalSession ? Handshake.Pending :
                 name == SessionProbe.UserSession && !userActive && state.CanAdmitUser &&
                 (UserLinkReady == null || UserLinkReady.IsCompletedSuccessfully));
    }
    internal void ObserveInitialStatus(ReadOnlySpan<byte> bytes)
    {
        Handshake.Observe(bytes);
        Progress?.Invoke(Handshake.Result == 0 ? SharingEvent.InitialAccepted : SharingEvent.InitialData);
        // Signal and the initial application use independent streams. The
        // signal admission decision may already have completed successfully.
        if (StopOnMobileFailure && Handshake.Result is > 0)
            completed.TrySetResult();
    }
    internal async Task WaitForActivationAsync(CancellationToken token)
    {
        // An incoming TCP open can overtake an in-flight activation reply
        // on either transport. Do not wait for unsolicited opens or ever
        // treat expiry as admission. The caller rechecks the live state.
        if (!state.ActivationRequested || completed.Task.IsCompleted)
            return;
        try
        {
            if (!state.CanAdmitUser)
                await activationFinished.Task.WaitAsync(TimeSpan.FromMilliseconds(1200), token);
            if (state.CanAdmitUser && UserLinkReady is { IsCompleted: false } link && !completed.Task.IsCompleted)
            {
                // An early BR data open must never block receipt of the
                // invitation or be acknowledged on an unverified network.
                Trace?.Invoke(LinkEvent.DataWaitingForLink);
                await Task.WhenAny(link, completed.Task).WaitAsync(TimeSpan.FromSeconds(10), token);
            }
        }
        catch (TimeoutException) { }
    }
    public async Task<PeerRouteConfiguration.Reply> ConfigurePeerRouteAsync(AssignedSharingSource source,CancellationToken token)
    {
        var request=new RouteRequest(source,new(TaskCreationOptions.RunContinuationsAsynchronously));
        lock(ownership){if(stopping||!userActive||!state.CanAdmitUser||routeRequest is not null)throw new InvalidOperationException("No owned active user route operation is available.");routeRequest=request;}
        if(!commands.Writer.TryWrite(request))throw new IOException("Local network command queue is unavailable.");
        return await request.Done.Task.WaitAsync(token);
    }
    private void Record(object entry){events.Enqueue(entry);while(events.Count>128)events.TryDequeue(out _);}
    private async Task SendEffects(IApplicationByteSession session,IEnumerable<PreparedModemSend> initial,CancellationToken token)
    {
        var sends=new Queue<PreparedModemSend>(initial);
        try
        {
            while (sends.TryDequeue(out var send))
            using (send)
            {
                if (send.Purpose == ModemSendPurpose.ActivateNetwork)
                {
                    token.ThrowIfCancellationRequested();
                    if (Handshake.Result is > 0 || completed.Task.IsCompleted)
                        throw new InvalidOperationException("The mobile request has already ended.");
                    activationAttempted = true;
                }
                await session.SendAsync(send.Payload,token);
                foreach (var next in state.MarkWritten(send)) sends.Enqueue(next);
                if (Trace != null && send.Purpose != ModemSendPurpose.ConfigurePeerRoute)
                    Trace(send.Purpose switch
                    {
                        ModemSendPurpose.Capability => LinkEvent.CapabilityWritten,
                        ModemSendPurpose.RilSupport => LinkEvent.RilSupportWritten,
                        ModemSendPurpose.RilHandshake => LinkEvent.RilHandshakeWritten,
                        ModemSendPurpose.ActivateNetwork => LinkEvent.ActivationWritten,
                        ModemSendPurpose.SetupDataCall => LinkEvent.SetupWritten,
                        ModemSendPurpose.DeactivateNetwork => LinkEvent.DeactivationWritten,
                        _ => LinkEvent.ModemStopped
                    });
                Record(new { kind="ModemEffectWritten", purpose=send.Purpose.ToString(), bytes=send.Payload.Length });
            }
        }
        finally{while(sends.TryDequeue(out var remaining))remaining.Dispose();}
    }
    private async Task HandleControl(IApplicationByteSession session,ReadOnlyMemory<byte> message,CancellationToken token)
    {
        int capabilities = state.CapabilityResponsesWritten;
        bool? available = state.MobileAvailable;
        bool initializedBefore = IsControlInitialized, activeBefore = state.CanAdmitUser;
        var configuration = state.Configuration;
        bool activationWritten = state.ActivationWritten;
        await SendEffects(session, state.HandleControl(message.Span), token);
        if (state.CapabilityResponsesWritten > capabilities) Progress?.Invoke(SharingEvent.Capability);
        if (!initializedBefore && state.RilHandshakeConfirmed && state.RilSupportWritten)
            Progress?.Invoke(SharingEvent.ModemReady);
        if (state.MobileAvailable != available && state.MobileAvailable is bool enabled)
            Progress?.Invoke(enabled ? SharingEvent.MobileAvailable : SharingEvent.MobileUnavailable);
        if (!activationWritten && state.ActivationWritten) Progress?.Invoke(SharingEvent.ActivationSent);
        if (!activeBefore && state.CanAdmitUser) Progress?.Invoke(SharingEvent.ActivationAccepted);
        if (state.CanAdmitUser || state.ActivationRefusal.HasValue)
            activationFinished.TrySetResult();
        if (configuration == null && state.Configuration != null)
        {
            if (!state.Configuration.ConfigurationCandidate) Trace?.Invoke(LinkEvent.ConfigurationInvalid);
            Progress?.Invoke(SharingEvent.ConfigurationReceived);
        }
        if(state.Configuration is {} cfg) configurationReady.TrySetResult(cfg);
        if (StopOnMobileFailure && (ActivationRefusal.HasValue || state.Configuration is { ConfigurationCandidate: false }))
            completed.TrySetResult();
        if(state.PeerRouteReply is {} reply)routeRequest?.Done.TrySetResult(reply);
        if(state.RilHandshakeConfirmed&&state.RilSupportWritten){Volatile.Write(ref initialized,1);Volatile.Write(ref proofObserved,1);}
        Record(new{kind="ModemStateObserved",origin=session.SessionName,state=state.Metadata()});
    }
    private async Task ReadUserControls(IApplicationByteSession session,CancellationToken token)
    {
        while(!token.IsCancellationRequested)
        {
            byte[] message=await session.ReceiveAsync(token);bool transferred=false;
            try
            {
                observeUser?.Invoke(message);Interlocked.Increment(ref userMessages);
                var command=new UserControl(session,message,new(TaskCreationOptions.RunContinuationsAsynchronously));
                await commands.Writer.WriteAsync(command,token);transferred=true;await command.Done.Task.WaitAsync(token);
            }
            finally{if(!transferred)CryptographicOperations.ZeroMemory(message);}
        }
    }
    public async Task HandleSessionAsync(IApplicationByteSession session,CancellationToken token)
    {
        bool signal=session.SessionName==SessionProbe.SignalSession;long id;var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (ownership)
        {
            if (!CanAdmit(session.SessionName) || (signal && !Handshake.AdmitSignal()))
                throw new InvalidOperationException("Session was not admitted by the current modem state.");
            if (!signal) userActive = true;
            id = ++nextId;
            running.Add(id, done.Task);
        }
        using var life=CancellationTokenSource.CreateLinkedTokenSource(token,stop.Token);
        Task<byte[]>? incoming=null;Task<bool>? localReady=null;Task? userRead=null,userOperation=null;
        try
        {
            Record(new{kind="ModemApplicationSessionStarted",session.SessionName,session.Mtu,transport=session.Transport.ToString()});
            Progress?.Invoke(signal
                ? session.Transport == ApplicationTransport.TcpDirect ? SharingEvent.SignalTcp : SharingEvent.SignalBluetooth
                : session.Transport == ApplicationTransport.TcpDirect ? SharingEvent.UserTcp : SharingEvent.UserBluetooth);
            if(!signal)
            {
                Interlocked.Increment(ref userObserved);if(session.Transport==ApplicationTransport.TcpDirect)Interlocked.Increment(ref tcpUserObserved);
                userRead=ReadUserControls(session,life.Token);userOperation=userHandler(new(session.SessionName,session.Mtu,session.Transport),this,life.Token);
                await await Task.WhenAny(userRead,userOperation);return;
            }
            while(!life.IsCancellationRequested)
            {
                incoming??=session.ReceiveAsync(life.Token);localReady??=commands.Reader.WaitToReadAsync(life.Token).AsTask();
                if(await Task.WhenAny(incoming,localReady)==localReady)
                {
                    bool ready=await localReady;localReady=null;if(!ready)break;
                    while(commands.Reader.TryRead(out var command))
                    {
                        if(command is RouteRequest route)
                        {try{await SendEffects(session,new[]{state.PreparePeerRoute(route.Source)},life.Token);}catch(Exception e){route.Done.TrySetException(e);throw;}}
                        else if(command is UserControl user)
                        {try{await HandleControl(user.Session,user.Payload,life.Token);user.Done.TrySetResult();}catch(Exception e){user.Done.TrySetException(e);throw;}finally{CryptographicOperations.ZeroMemory(user.Payload);}}
                    }
                    continue;
                }
                byte[] message=await incoming;incoming=null;try{await HandleControl(session,message,life.Token);}finally{CryptographicOperations.ZeroMemory(message);}
            }
        }
        catch(OperationCanceledException)when(life.IsCancellationRequested){}
        catch(Exception e)
        {
            Trace?.Invoke(e switch
            {
                NotSupportedException => LinkEvent.ModemUnsupported,
                InvalidDataException => LinkEvent.ModemInvalidData,
                _ => LinkEvent.ModemStopped
            });
            completed.TrySetException(e);
            Record(new{kind="ModemSessionFailed",reason=e.GetType().Name,method=e.TargetSite?.Name,protocolReason=e.TargetSite?.DeclaringType==typeof(PeerRouteConfiguration)?e.Message:null,routeDecision=e.Data["RouteDecision"],unboundSocketSourceMatches=e.Data["UnboundSocketSourceMatches"],socketNativeError=e.Data["SocketNativeError"],socketSourceMatchesAfterFailure=e.Data["SocketSourceMatchesAfterFailure"]});
            throw;
        }
        finally
        {
            life.Cancel();
            if(signal)
            {
                Volatile.Write(ref initialized,0);
                if(incoming is not null){try{byte[] remaining=await incoming;CryptographicOperations.ZeroMemory(remaining);}catch{}}
                if(localReady is not null){try{await localReady;}catch{}}
                var ended=new IOException("Signal ended before local control completion.");routeRequest?.Done.TrySetException(ended);
                while(commands.Reader.TryRead(out var queued)){if(queued is UserControl user){CryptographicOperations.ZeroMemory(user.Payload);user.Done.TrySetException(ended);}else if(queued is RouteRequest route)route.Done.TrySetException(ended);}
                try
                {
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    if (activationAttempted && state.PrepareCleanup() is { } send)
                        await SendEffects(session, [send], cleanup.Token);
                }
                catch(Exception e){Record(new{kind="ModemCleanupFailed",reason=e.GetType().Name});}
                completed.TrySetResult();
            }
            else{foreach(var task in new[]{userRead,userOperation})if(task is not null){try{await task;}catch{}}}
            lock(ownership){if(!signal)userActive=false;running.Remove(id);}done.TrySetResult();
        }
    }
    public async ValueTask DisposeAsync()
    {
        Task[] handlers;lock(ownership){if(stopping)return;stopping=true;handlers=running.Values.ToArray();}
        activationFinished.TrySetResult();
        Volatile.Write(ref initialized,0);stop.Cancel();commands.Writer.TryComplete();await Task.WhenAll(handlers);state.Dispose();stop.Dispose();completed.TrySetResult();
    }
}
