using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace HwCommShare.Independent;

/// <summary>One post-auth P2P control reader. Its key is borrowed only until the paired continuation exits.</summary>
public sealed class P2pAuthenticatedChannel : IAsyncDisposable
{
    private sealed record Pending(long Sequence,TaskCompletionSource<TcpDirectProtocol.EndpointReply> Completion);
    private readonly Stream stream;private readonly ReadOnlyMemory<byte> key;private readonly long authSequence;
    private readonly P2pAuthRole role;private readonly IPAddress local,peer;private readonly int businessPort,uid;
    private readonly SemaphoreSlim writer=new(1,1),requestGate=new(1,1);
    private readonly CancellationTokenSource life;private readonly Task pump;private readonly ConcurrentQueue<object> events=new();
    private Pending? pending;private long nextOuter,linkTransfer;private int disposed;private readonly OwnedP2pLinkLease? linkLease;
    public IReadOnlyList<object> Events=>events.ToArray();
    public Task Completion=>pump;
    private readonly Action<SharingEvent>? progress;
    private readonly LinkTrace? trace;
    private TaskCompletionSource<SharingEvent>? ownerCheck;
    public P2pAuthenticatedChannel(P2pAuthenticatedContext context,TcpListener boundBusinessListener,int uid,CancellationToken token,OwnedP2pLinkLease? linkLease=null)
        :this(context,boundBusinessListener,uid,token,linkLease,null){}
    internal P2pAuthenticatedChannel(P2pAuthenticatedContext context,TcpListener boundBusinessListener,int uid,CancellationToken token,
        OwnedP2pLinkLease? linkLease,Action<SharingEvent>? progress,LinkTrace? trace=null)
        :this(context.Stream,context.Key,context.AuthSequence,context.LocalRole,context.NextOuterSequence,BoundAddress(boundBusinessListener),context.PeerAddress,((IPEndPoint)boundBusinessListener.LocalEndpoint).Port,uid,token,linkLease,progress,trace){}
    private static IPAddress BoundAddress(TcpListener listener)
    {
        if(!listener.Server.IsBound||listener.LocalEndpoint is not IPEndPoint endpoint)throw new InvalidOperationException("A real business listener must be bound before P2P endpoint service.");
        TcpDirectProtocol.ValidateAddress(endpoint.Address);return endpoint.Address;
    }
    // Trusted core constructor also permits linked in-memory validation, without opening a real device.
    internal P2pAuthenticatedChannel(Stream stream,ReadOnlyMemory<byte> key,long authSequence,P2pAuthRole role,long nextOuter,IPAddress local,IPAddress peer,int businessPort,int uid,CancellationToken token,OwnedP2pLinkLease? linkLease=null,Action<SharingEvent>? progress=null,LinkTrace? trace=null)
    {
        if(key.Length is not(16 or 32)||authSequence==0||!P2pAuthSequence.IsOwn(role,nextOuter)||businessPort is <1 or >65535||uid<0)throw new ArgumentException("Invalid authenticated P2P context.");
        TcpDirectProtocol.ValidateAddress(local);TcpDirectProtocol.ValidateAddress(peer);if(local.Equals(peer))throw new InvalidDataException("P2P peers cannot share an address.");
        this.stream=stream;this.key=key;this.authSequence=authSequence;this.role=role;this.nextOuter=nextOuter;this.local=local;this.peer=peer;this.businessPort=businessPort;this.uid=uid;this.linkLease=linkLease;
        // A buffered peer request can complete synchronously in PumpAsync.
        this.progress=progress;
        this.trace=trace;
        life=CancellationTokenSource.CreateLinkedTokenSource(token);pump=PumpAsync();
    }
    private async Task SendAsync(int module,long transfer,int flag,byte[] json,CancellationToken token)
    {
        byte[] cipher=[];
        try
        {
            cipher=SoftBusSessionCipher.Encrypt(key.Span,authSequence,json);await writer.WaitAsync(token);
            try{long sequence=nextOuter;nextOuter=checked(nextOuter+2);await P2pTcpAuthenticationServer.WriteAsync(stream,new(14,sequence,3,SoftBusFrames.EncodeAuthentication(new(0xFFFF0004,module,transfer,flag,cipher))),token);}
            finally{writer.Release();}
        }
        finally{CryptographicOperations.ZeroMemory(json);CryptographicOperations.ZeroMemory(cipher);}
    }
    internal async Task CheckOwnerAsync(CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        if (linkLease?.CheckGroup == null || role != P2pAuthRole.Client)
            throw new InvalidOperationException("A registered group client is required.");
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, life.Token);
        request.Token.ThrowIfCancellationRequested();
        linkLease.EnsureOwned();
        if (pump.IsCompleted) await pump;
        // V1 replies carry the sender's sequence, not an echo of our own.
        // Only one query is ever sent on this new Wi-Fi auth connection.
        var check = new TaskCompletionSource<SharingEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Interlocked.CompareExchange(ref ownerCheck, check, null) != null)
            throw new InvalidOperationException("The group owner was already queried.");
        progress?.Invoke(SharingEvent.CheckingOwner);
        await SendAsync(WifiDirectNegotiation.P2pModule, Interlocked.Increment(ref linkTransfer), 0,
            WifiDirectNegotiation.InterfaceRequest.ToArray(), request.Token);
        trace?.Invoke(LinkEvent.OwnerQuerySent);
        try
        {
            await Task.WhenAny(check.Task, pump).WaitAsync(TimeSpan.FromMilliseconds(1200), request.Token);
        }
        catch (TimeoutException)
        {
            // Older phones can omit this optional response. They still
            // have to complete the authenticated endpoint and service opens.
            check.TrySetResult(SharingEvent.OwnerNoReply);
        }
        request.Token.ThrowIfCancellationRequested();
        if (pump.IsCompleted) await pump;
        progress?.Invoke(await check.Task);
        linkLease.EnsureOwned();
    }
    public async Task<TcpDirectProtocol.EndpointReply> RequestEndpointAsync(CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed)!=0,this);
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token,life.Token);deadline.CancelAfter(TimeSpan.FromSeconds(10));
        await requestGate.WaitAsync(deadline.Token);Pending? owned=null;
        try
        {
            if(pump.IsCompleted)await pump;
            long transfer=System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(RandomNumberGenerator.GetBytes(8))&0x3FFFFFFFFFFFFFFE;transfer+=2;
            owned=new(transfer,new(TaskCreationOptions.RunContinuationsAsynchronously));
            if(Interlocked.CompareExchange(ref pending,owned,null)is not null)throw new InvalidOperationException("An endpoint request is already pending.");
            await SendAsync(16,transfer,0,TcpDirectProtocol.CreateEndpointRequest(local,businessPort,peer,uid),deadline.Token);
            trace?.Invoke(LinkEvent.EndpointSent);
            return await owned.Completion.Task.WaitAsync(deadline.Token);
        }
        finally{if(owned is not null)Interlocked.CompareExchange(ref pending,null,owned);requestGate.Release();}
    }
    private async Task PumpAsync()
    {
        try
        {
            for(int count=0;count<256;count++)
            {
                var outer=await P2pTcpAuthenticationServer.ReadAsync(stream,life.Token);
                trace?.Invoke(LinkEvent.WifiControl);
                if(outer.Module!=14||outer.Flag!=3||!P2pAuthSequence.IsPeer(role,outer.Sequence))throw new InvalidDataException("Invalid post-auth P2P transport role.");
                var inner=SoftBusFrames.DecodeAuthentication(outer.Payload);
                if(inner.DataType!=0xFFFF0004||inner.Sequence<0||inner.Flag is <0 or >1)throw new InvalidDataException("Invalid post-auth P2P control frame.");
                byte[] plain=SoftBusSessionCipher.Decrypt(key.Span,authSequence,inner.Payload);
                try
                {
                    if(inner.Module==16&&inner.Flag==0)
                    {
                        _=TcpDirectProtocol.ParseEndpointRequest(plain,peer,local);
                        if (linkLease?.PeerDisconnected != null) linkLease.EnsureOwned();
                        // A peer can act on the reply on another transport
                        // before WriteAsync resumes. Record the validated
                        // request first, just like the BR callback path.
                        progress?.Invoke(SharingEvent.WifiEndpoint);
                        await SendAsync(16,inner.Sequence,1,TcpDirectProtocol.CreateEndpointReply(local,businessPort,uid),life.Token);
                        trace?.Invoke(LinkEvent.WifiEndpointSent);
                        events.Enqueue(new{kind="PeerEndpointRequestServed",module=16,actualBusinessPort=businessPort});
                    }
                    else if(inner.Module==16&&inner.Flag==1)
                    {
                        var request=Volatile.Read(ref pending);
                        if(request is null||request.Sequence!=inner.Sequence)throw new InvalidDataException("Unmatched authenticated P2P endpoint reply.");
                        try{var endpoint=TcpDirectProtocol.ParseEndpointReply(plain,peer);if(!request.Completion.TrySetResult(endpoint))throw new InvalidDataException("Duplicate endpoint completion.");}
                        catch(Exception e)when(e is TcpDirectProtocol.PeerRejectedException or InvalidDataException or JsonException or NotSupportedException){request.Completion.TrySetException(e);if(e is not TcpDirectProtocol.PeerRejectedException)throw;}
                        events.Enqueue(new{kind="OwnEndpointRequestCompleted",module=16});
                    }
                    else if(inner.Module==15&&inner.Flag==0)
                    {
                        ReadOnlyMemory<byte> json=plain;if(json.Span[^1]==0)json=json[..^1];using var document=JsonDocument.Parse(json);
                        var root=document.RootElement;
                        var names=new HashSet<string>(StringComparer.Ordinal);foreach(var property in root.EnumerateObject())if(!names.Add(property.Name))throw new InvalidDataException("Duplicate link-control field.");
                        int command=root.GetProperty("KEY_COMMAND_TYPE").GetInt32();events.Enqueue(new{kind="LegacyP2pCommandReceived",command});
                        if(command==13)
                        {if(root.GetProperty("KEY_IP").GetString()!=peer.ToString())throw new InvalidDataException("Repeated link handshake changed the authenticated address.");events.Enqueue(new{kind="RepeatedPairedLinkHandshakeObserved"});}
                        else if (command == OwnedP2pLinkLease.InterfaceResponse && linkLease?.CheckGroup != null)
                        {
                            if (Volatile.Read(ref ownerCheck) is not { } check) continue;
                            var outcome = linkLease.CheckOwner(root);
                            if (outcome == SharingEvent.OwnerChanged)
                            {
                                progress?.Invoke(outcome);
                                throw new InvalidDataException("The group owner no longer matches the authenticated invitation.");
                            }
                            if (!check.TrySetResult(outcome))
                                progress?.Invoke(outcome);
                        }
                        else if (command == 17 && linkLease?.CheckGroup != null)
                        {
                            // V1 GC Wi-Fi config notification is informational.
                            // Never use it to change the local network.
                            continue;
                        }
                        else if (command == OwnedP2pLinkLease.InterfaceQuery && linkLease?.PeerDisconnected != null)
                        {
                            trace?.Invoke(LinkEvent.WifiInterfaceQuery);
                            if (linkLease.InterfaceReply(root, local) is { } info)
                            {
                                await SendAsync(15,Interlocked.Increment(ref linkTransfer),0,info,life.Token);
                                trace?.Invoke(LinkEvent.WifiInterfaceSent);
                            }
                            else trace?.Invoke(LinkEvent.WifiInterfaceIgnored);
                        }
                        else if (command == OwnedP2pLinkLease.Connect && linkLease?.CheckGroup != null)
                        {
                            var reply = linkLease.ConfirmGroup(root);
                            progress?.Invoke(reply == null ? SharingEvent.GroupMismatch : SharingEvent.WifiGroup);
                            if (reply != null)
                            {
                                await SendAsync(15, Interlocked.Increment(ref linkTransfer), 0, reply, life.Token);
                                trace?.Invoke(LinkEvent.WifiGroupReply);
                            }
                        }
                        else if (command is OwnedP2pLinkLease.Reuse or OwnedP2pLinkLease.Disconnect ||
                            command == OwnedP2pLinkLease.ForceDisconnect && linkLease?.PeerDisconnected != null)
                        {
                            if(linkLease is null)throw new NotSupportedException("No owned group lease was registered for reuse.");
                            byte[]? reply=linkLease.Handle(root);
                            if (command == OwnedP2pLinkLease.Reuse) progress?.Invoke(SharingEvent.WifiReuse);
                            if(reply is not null)await SendAsync(15,Interlocked.Increment(ref linkTransfer),0,reply,life.Token);
                            if (reply != null) trace?.Invoke(LinkEvent.WifiReuseSent);
                            events.Enqueue(new{kind="OwnedGroupLeaseUpdated",command,remoteUseRetained=linkLease.RemoteUseRetained});
                        }
                        else throw new NotSupportedException("Unsupported post-auth P2P link message.");
                    }
                    else throw new NotSupportedException("Unsupported post-auth P2P module.");
                }
                finally{CryptographicOperations.ZeroMemory(plain);}
            }
            throw new InvalidDataException("P2P control event limit reached.");
        }
        catch(Exception e)
        {
            if (!life.IsCancellationRequested)
                trace?.Invoke(LinkEvent.ControlStopped, (e as SocketException ?? e.InnerException as SocketException)?.NativeErrorCode);
            Volatile.Read(ref pending)?.Completion.TrySetException(e);
            throw;
        }
    }
    public async ValueTask DisposeAsync()
    {
        if(Interlocked.Exchange(ref disposed,1)!=0)return;life.Cancel();
        try{await pump;}catch(Exception e){events.Enqueue(new{kind="ControlPumpStopped",reason=e.GetType().Name});}
        finally{await requestGate.WaitAsync();requestGate.Release();life.Dispose();writer.Dispose();requestGate.Dispose();}
    }
}
