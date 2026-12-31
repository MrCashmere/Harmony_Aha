using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using HwCommShare.Independent.Protocol;

namespace HwCommShare.Independent;

/// <summary>Application sessions over routed BR frames. The physical BR reader remains with the runtime.</summary>
public sealed partial class BrProxyApplicationService : IAsyncDisposable
{
    private readonly Action<SharingEvent>? progress;
    private readonly LinkTrace? trace;
    private Task<P2pAuthenticatedContext>? linkReady;
    private readonly Func<CancellationToken, Task>? waitForActivation;
    private Task<ConnectionFrame>? reading;
    private (ConnectionFrame Open, Task Approval)? earlyUser;
    private sealed class Session : IApplicationByteSession,IDisposable
    {
        internal readonly short Local;internal readonly AuthenticatedProxyProtocol.IncomingHandshake Incoming;
        internal readonly AuthenticatedProxyProtocol.BusinessAssembler Assembler;
        internal readonly ReadOnlyMemory<byte> AuthKey;internal readonly long AuthSeq;
        internal readonly TaskCompletionSource Done=new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly BrProxyApplicationService owner;private readonly SemaphoreSlim sender=new(1,1);
        private readonly Channel<byte[]> messages=Channel.CreateBounded<byte[]>(new BoundedChannelOptions(16){SingleReader=true,SingleWriter=true,FullMode=BoundedChannelFullMode.Wait});
        private int closed,reading,sequence;
        internal bool Closed=>Volatile.Read(ref closed)!=0;
        internal Session(BrProxyApplicationService owner,short local,AuthenticatedProxyProtocol.IncomingHandshake incoming,ReadOnlyMemory<byte> authKey,long authSeq)
        {this.owner=owner;Local=local;Incoming=incoming;AuthKey=authKey;AuthSeq=authSeq;Assembler=new(local,incoming.PeerChannelId,incoming.SessionKey32);}
        public string SessionName=>Incoming.TargetSession;public int Mtu=>Incoming.Mtu;
        public ApplicationTransport Transport=>ApplicationTransport.BrProxy;
        internal void Post(byte[] bytes)
        {if(bytes.Length>Mtu||!messages.Writer.TryWrite(bytes)){CryptographicOperations.ZeroMemory(bytes);throw new IOException("Application receive queue is full or closed.");}}
        internal bool Close(Exception? error=null){bool first=Interlocked.Exchange(ref closed,1)==0;messages.Writer.TryComplete(error);return first;}
        public async Task<byte[]> ReceiveAsync(CancellationToken token)
        {
            if(Interlocked.CompareExchange(ref reading,1,0)!=0)throw new InvalidOperationException("Only one application reader is allowed.");
            try{return await messages.Reader.ReadAsync(token);}catch(ChannelClosedException e){throw new EndOfStreamException("Application channel closed.",e);}finally{Volatile.Write(ref reading,0);}
        }
        internal async Task SendPacket(int number,int flag,ReadOnlyMemory<byte> data,CancellationToken token)
        {
            ObjectDisposedException.ThrowIf(Closed,this);if(data.Length>Mtu)throw new InvalidDataException("Application MTU exceeded.");
            await sender.WaitAsync(token);
            try{foreach(var part in AuthenticatedProxyProtocol.CreateBusinessFrames(Local,Incoming.PeerChannelId,Incoming.SessionKey32,number,flag,data.Span))await owner.Send(part,flag==1?1:3,token);}
            catch{Close();throw;}finally{sender.Release();}
        }
        public Task SendAsync(ReadOnlyMemory<byte> data,CancellationToken token)
        {int next=Interlocked.Add(ref sequence,2);if(next<=0)throw new InvalidOperationException("Application sequence exhausted.");return SendPacket(next,0,data,token);}
        public void Dispose(){Close();while(messages.Reader.TryRead(out var bytes))CryptographicOperations.ZeroMemory(bytes);Assembler.Dispose();CryptographicOperations.ZeroMemory(Incoming.SessionKey32);sender.Dispose();}
    }
    private readonly ISessionProbeTransport inbox;private readonly ReadOnlyMemory<byte> key;private readonly long authSequence;
    private ReadOnlyMemory<byte> alternateKey;private long alternateAuthSequence;
    private readonly string ownUuid,peerUuid;private readonly int pid,uid;
    private readonly Func<string,bool> admit;private readonly Func<IApplicationByteSession,CancellationToken,Task> handler;
    private readonly Dictionary<short,Session> sessions=new();private readonly HashSet<short> used=new();
    private readonly ConcurrentQueue<object> events=new();private readonly CancellationTokenSource life;private readonly Task reader;
    private long outerSequence;private int disposed;
    public IReadOnlyList<object> Events=>events.ToArray();public Task Completion=>reader;
    public BrProxyApplicationService(BrSessionInbox inbox,AuthenticatedSessionContext auth,int pid,int uid,Func<string,bool> admit,Func<IApplicationByteSession,CancellationToken,Task> handler,CancellationToken token,
        ReadOnlyMemory<byte> alternateKey=default,long alternateAuthSequence=0)
        :this(inbox,auth.Key,auth.AuthSequence,auth.Own.SoftBusUuid,auth.PeerUuid,pid,uid,admit,handler,token,alternateKey,alternateAuthSequence){}
    internal BrProxyApplicationService(ISessionProbeTransport inbox,ReadOnlyMemory<byte> key,long authSequence,string ownUuid,string peerUuid,int pid,int uid,Func<string,bool> admit,Func<IApplicationByteSession,CancellationToken,Task> handler,CancellationToken token,
        ReadOnlyMemory<byte> alternateKey=default,long alternateAuthSequence=0,
        Action<SharingEvent>? progress=null, Func<CancellationToken, Task>? waitForActivation=null,
        SharedModemRuntime? initialModem=null, LinkTrace? trace=null, Task<P2pAuthenticatedContext>? linkReady=null)
    {
        this.progress = progress;
        this.trace = trace;
        this.linkReady = linkReady;
        this.waitForActivation = waitForActivation;
        this.inbox=inbox;this.key=key;this.authSequence=authSequence;this.alternateKey=alternateKey;this.alternateAuthSequence=alternateAuthSequence;
        this.ownUuid=ownUuid;this.peerUuid=peerUuid;this.pid=pid;this.uid=uid;this.admit=admit;this.handler=handler;
        outerSequence=BinaryPrimitives.ReadInt64LittleEndian(RandomNumberGenerator.GetBytes(8))&0x3FFFFFFFFFFFFFFE;
        life=CancellationTokenSource.CreateLinkedTokenSource(token);
        if (initialModem != null)
        {
            initialOpen = new(TaskCreationOptions.RunContinuationsAsynchronously);
            reader = StartWithInitialAsync(initialModem);
        }
        else reader=ReadAsync();
    }
    private void Record(object value){events.Enqueue(value);while(events.Count>128)events.TryDequeue(out _);}
    private async Task Send(byte[] bytes,int flag,CancellationToken token)
    {try{await inbox.WriteFrameAsync(new(13,Interlocked.Add(ref outerSequence,2),flag,bytes),TimeSpan.FromSeconds(3),token);}finally{CryptographicOperations.ZeroMemory(bytes);}}
    private short Allocate()
    {for(int id=1;id<=short.MaxValue;id++){short value=(short)id;if(used.Add(value))return value;}throw new InvalidOperationException("Application channel IDs exhausted.");}
    private bool TryDecryptControlWithPeerKeys(DeviceManagerProtocol.Packet packet,out JsonDocument? document,out ReadOnlyMemory<byte> matchedKey,out long matchedSeq)
    {
        document=null;matchedKey=default;matchedSeq=0;
        if(packet.Payload.Length<=32)return false;
        uint keyIdx=BinaryPrimitives.ReadUInt32LittleEndian(packet.Payload);
        bool hasAlt=alternateKey.Length==32;
        bool tryAltFirst=hasAlt&&keyIdx==unchecked((uint)alternateAuthSequence)&&keyIdx!=unchecked((uint)authSequence);
        (ReadOnlyMemory<byte> k,long s) first=tryAltFirst?(alternateKey,alternateAuthSequence):(key,authSequence);
        (ReadOnlyMemory<byte> k,long s) second=tryAltFirst?(key,authSequence):(alternateKey,alternateAuthSequence);
        try
        {
            document=AuthenticatedProxyProtocol.DecryptControl(packet,first.k.Span,first.s);
            matchedKey=first.k;matchedSeq=first.s;return true;
        }
        catch(Exception ex)when(ex is InvalidDataException or CryptographicException or JsonException or NotSupportedException){}
        if(hasAlt)
        {
            try
            {
                document=AuthenticatedProxyProtocol.DecryptControl(packet,second.k.Span,second.s);
                matchedKey=second.k;matchedSeq=second.s;return true;
            }
            catch(Exception ex)when(ex is InvalidDataException or CryptographicException or JsonException or NotSupportedException){}
        }
        return false;
    }
    // The activation reply may itself arrive on BR. Keep the one physical
    // reader running while waiting for at most one encrypted user open.
    private async Task<(ConnectionFrame Frame, bool Resumed)> NextAsync()
    {
        if (beforeInitialAck.TryDequeue(out var buffered))
            return (buffered, false);
        reading ??= inbox.ReadFrameAsync(TimeSpan.FromMinutes(1), life.Token);
        if (earlyUser is { } held && await Task.WhenAny(held.Approval, reading) == held.Approval)
        {
            earlyUser = null;
            await held.Approval;
            return (held.Open, true);
        }
        var next = reading;
        reading = null;
        return (await next, false);
    }
    private async Task ReadAsync()
    {
        while(!life.IsCancellationRequested)
        {
            foreach(var finished in sessions.Values.Where(x=>x.Done.Task.IsCompleted).ToArray()){sessions.Remove(finished.Local);finished.Dispose();}
            ConnectionFrame frame;
            bool resumed;
            try { (frame, resumed) = await NextAsync(); }
            catch (TimeoutException) { continue; }
            if(frame.Module!=13)throw new InvalidDataException("Unrouted module reached application module.");
            DeviceManagerProtocol.Packet packet;
            try{packet=DeviceManagerProtocol.Parse(frame.Payload);}
            catch(Exception ex)when(ex is InvalidDataException or ArgumentException)
            {
                trace?.Invoke(LinkEvent.ProxyMalformed);
                Record(new{kind="MalformedBrProxyPacketIgnored",reason=ex.GetType().Name});continue;
            }
            if (initialSession != null && packet.ReceiverChannelId == initialSession.Local && packet.Type == 2)
            {
                // IDs are never recycled on this connection. A delayed ACK
                // cannot revive a reset session or terminate its successors.
                if (!initialSession.Closed) ValidateRepeatedAck(packet, initialSession);
                continue;
            }
            if(packet.Type==1)
            {
                // Signal can be the phone's first return lane. Authenticate
                // it with BR immediately after the initial ACK. A second
                // key is available only after the Wi-Fi proof has completed.
                if (linkReady?.IsCompletedSuccessfully == true)
                {
                    var link = await linkReady;
                    alternateKey = link.Key;
                    alternateAuthSequence = link.AuthSequence;
                    linkReady = null;
                }
                if (!resumed) trace?.Invoke(LinkEvent.ProxyOpen);
                if(!TryDecryptControlWithPeerKeys(packet,out var document,out var matchedKey,out long matchedSeq)||document is null)
                {
                    trace?.Invoke(LinkEvent.ProxyAuthenticationFailed);
                    Record(new{kind="UnownedBrProxyHandshakeIgnored",cipher=packet.Cipher,bytes=packet.Payload.Length});continue;
                }
                using(document)
                {
                    var root=document.RootElement;
                    if(root.TryGetProperty("TYPE",out var typeProp)&&typeProp.ValueKind==JsonValueKind.Number&&typeProp.TryGetInt32(out int t)&&t==3)
                    {
                        if(!root.TryGetProperty("DEVICE_ID",out var devProp)||devProp.ValueKind!=JsonValueKind.String||!devProp.ValueEquals(peerUuid))
                        {
                            trace?.Invoke(LinkEvent.ProxyInnerPeerMismatch);
                            Record(new{kind="UnownedNativeInnerHandshakeIgnored"});continue;
                        }
                        progress?.Invoke(SharingEvent.BluetoothInner);
                        Record(new{kind="NativeInnerHandshakeNotOwned"});continue;
                    }
                    string name=root.TryGetProperty("DST_BUS_NAME",out var dstProp)&&dstProp.ValueKind==JsonValueKind.String?dstProp.GetString()??"":"";
                    if(name is not (SessionProbe.SignalSession or SessionProbe.UserSession))
                    {
                        trace?.Invoke(LinkEvent.ProxyOtherSession);
                        Record(new{kind="UnadmittedBrProxySessionIgnored",hasSignalOrUser=false});continue;
                    }
                    AuthenticatedProxyProtocol.IncomingHandshake incoming;
                    try{incoming=AuthenticatedProxyProtocol.ParseIncomingHandshake(packet,root,peerUuid,name);}
                    catch(Exception ex)when(ex is InvalidDataException or NotSupportedException or KeyNotFoundException or ArgumentException or FormatException or InvalidOperationException)
                    {
                        trace?.Invoke(ex switch
                        {
                            NotSupportedException => LinkEvent.ProxyUnsupportedOptions,
                            KeyNotFoundException => LinkEvent.ProxyMissingField,
                            _ => LinkEvent.ProxyInvalidOpen
                        });
                        progress?.Invoke(SharingEvent.UnsupportedProxy);Record(new{kind="InvalidBrProxyHandshakeIgnored",reason=ex.GetType().Name});continue;
                    }
                    bool owns=false;
                    try
                    {
                        if(incoming.SourceSession!=name||incoming.BusinessType!=2)
                        {
                            trace?.Invoke(incoming.SourceSession != name ? LinkEvent.ProxySourceMismatch : LinkEvent.ProxyNonByteSession);
                            progress?.Invoke(SharingEvent.UnsupportedProxy);Record(new{kind="UnsupportedBrProxyProfileIgnored",businessType=incoming.BusinessType});continue;
                        }
                        if (!resumed) trace?.Invoke(name == SessionProbe.SignalSession ? LinkEvent.ProxySignalDecoded : LinkEvent.ProxyUserDecoded);
                        var duplicate=sessions.Values.FirstOrDefault(x=>x.Incoming.PeerChannelId==incoming.PeerChannelId);
                        if(duplicate is not null)
                        {
                            // A retry for the same established channel is not
                            // a second admission. Never accept changed fields.
                            if (duplicate.Closed || duplicate.AuthSeq != matchedSeq ||
                                !CryptographicOperations.FixedTimeEquals(duplicate.AuthKey.Span, matchedKey.Span) ||
                                !CryptographicOperations.FixedTimeEquals(duplicate.Incoming.SessionKey32, incoming.SessionKey32) ||
                                duplicate.Incoming != (incoming with { SessionKey32 = duplicate.Incoming.SessionKey32 }))
                            {
                                trace?.Invoke(LinkEvent.ProxyRetryConflict);
                                Record(new { kind = "ConflictingBrProxyRetryIgnored" });
                                continue;
                            }
                            await Send(AuthenticatedProxyProtocol.CreateHandshakeAck(duplicate.Local,duplicate.Incoming,ownUuid,"org.hwcommshare.independent",pid,duplicate.AuthKey.Span,duplicate.AuthSeq,uid),3,life.Token);
                            trace?.Invoke(LinkEvent.ProxyRetryReplied);
                            continue;
                        }
                        if (!resumed && name == SessionProbe.UserSession && waitForActivation != null && earlyUser == null)
                        {
                            var approval = waitForActivation(life.Token);
                            if (!approval.IsCompleted)
                            {
                                trace?.Invoke(LinkEvent.ProxyApprovalPending);
                                earlyUser = (frame, approval);
                                continue;
                            }
                            await approval;
                        }
                        if (!admit(name))
                        {
                            trace?.Invoke(LinkEvent.ProxyAdmissionDenied);
                            Record(new { kind = "UnadmittedBrProxySessionIgnored", hasSignalOrUser = true });
                            continue;
                        }
                        var session=new Session(this,Allocate(),incoming,matchedKey,matchedSeq);if(!sessions.TryAdd(session.Local,session))throw new InvalidOperationException("Application ID collision.");owns=true;
                        try{await Send(AuthenticatedProxyProtocol.CreateHandshakeAck(session.Local,incoming,ownUuid,"org.hwcommshare.independent",pid,matchedKey.Span,matchedSeq,uid),3,life.Token);}
                        catch{sessions.Remove(session.Local);session.Dispose();session.Done.TrySetResult();throw;}
                        trace?.Invoke(LinkEvent.ProxyReplySent);
                        Record(new{kind="ApplicationOpened",transport="BR",session.SessionName,session.Mtu,usedAlternateKey=matchedSeq!=authSequence});_ = HandleOwned(session);
                    }
                    finally{if(!owns)CryptographicOperations.ZeroMemory(incoming.SessionKey32);}
                }
                continue;
            }
            if(!sessions.TryGetValue(packet.ReceiverChannelId,out var target)||target.Closed||packet.SenderChannelId!=target.Incoming.PeerChannelId)
            {
                trace?.Invoke(LinkEvent.ProxyUnknownChannel);
                Record(new{kind="UnknownBrProxyChannelIgnored",type=packet.Type});continue;
            }
            if(packet.Type is 3 or 4 or 5)
            {
                using var document=AuthenticatedProxyProtocol.DecryptControl(packet,target.AuthKey.Span,target.AuthSeq);
                if(document.RootElement.GetProperty("IDENTITY").GetString()!=target.Incoming.Identity)throw new InvalidDataException("Application control identity changed.");
                if (packet.Type is 4 or 5) trace?.Invoke(LinkEvent.ProxyKeepAlive);
                if(packet.Type==4)await Send(AuthenticatedProxyProtocol.CreateControl(5,target.Local,target.Incoming.PeerChannelId,target.Incoming.Identity,target.AuthKey.Span,target.AuthSeq),3,life.Token);
                if (packet.Type == 3 && target.Close())
                {
                    if (target != initialSession)
                    {
                        trace?.Invoke(target.SessionName == SessionProbe.SignalSession ? LinkEvent.ProxySignalClosed : LinkEvent.ProxyUserClosed);
                        continue;
                    }
                    if (trace != null) ObserveInitialReset(document.RootElement, trace);
                    initialOwner!.Handshake.InitialClosed();
                    progress?.Invoke(SharingEvent.InitialClosed);
                    target.Done.TrySetResult();
                }
                continue;
            }
            if(packet.Type!=0)throw new InvalidDataException("Unexpected application packet type.");
            var business=target.Assembler.Accept(packet);
            if(business is null) { trace?.Invoke(LinkEvent.ProxyPartialData); continue; }
            bool delivered=false;
            try
            {
                if(business.Flags==1)throw new InvalidDataException("Unsolicited application ACK.");
                if(business.Flags==2){byte[] ack=new byte[4];BinaryPrimitives.WriteInt32BigEndian(ack,business.Sequence);await target.SendPacket(business.Sequence,1,ack,life.Token);}
                if (target == initialSession)
                {
                    if (business.Payload.Length > target.Mtu)
                        throw new InvalidDataException("Initial application MTU exceeded.");
                    initialOwner!.ObserveInitialStatus(business.Payload);
                }
                else
                {
                    trace?.Invoke(target.SessionName == SessionProbe.SignalSession ? LinkEvent.ProxySignalData : LinkEvent.ProxyUserData);
                    target.Post(business.Payload);
                    delivered=true;
                }
            }
            finally{if(!delivered)CryptographicOperations.ZeroMemory(business.Payload);}
        }
    }
    private async Task HandleOwned(Session session)
    {
        try{await handler(session,life.Token);}
        catch(Exception e){Record(new{kind="ApplicationHandlerStopped",session.SessionName,reason=e.GetType().Name});}
        finally
        {
            if(session.Close())
            {
                try{using var cleanup=new CancellationTokenSource(TimeSpan.FromSeconds(2));await Send(AuthenticatedProxyProtocol.CreateControl(3,session.Local,session.Incoming.PeerChannelId,session.Incoming.Identity,session.AuthKey.Span,session.AuthSeq),1,cleanup.Token);}
                catch(Exception e){Record(new{kind="ApplicationResetFailed",reason=e.GetType().Name});}
            }
            session.Close();session.Done.TrySetResult();
        }
    }
    public async ValueTask DisposeAsync()
    {
        if(Interlocked.Exchange(ref disposed,1)!=0)return;life.Cancel();
        try{await reader;}catch(Exception e){Record(new{kind="ApplicationReaderStopped",reason=e.GetType().Name});}
        if (reading != null)
        {
            try { await reading; }
            catch (Exception e) { Record(new { kind = "PendingReadStopped", reason = e.GetType().Name }); }
            reading = null;
        }
        earlyUser = null;
        while (beforeInitialAck.TryDequeue(out var buffered))
            CryptographicOperations.ZeroMemory(buffered.Payload);
        var owned=sessions.Values.ToArray();
        foreach(var session in owned)
        {
            if(session.Close()){try{using var cleanup=new CancellationTokenSource(TimeSpan.FromSeconds(2));await Send(AuthenticatedProxyProtocol.CreateControl(3,session.Local,session.Incoming.PeerChannelId,session.Incoming.Identity,session.AuthKey.Span,session.AuthSeq),1,cleanup.Token);}catch(Exception e){Record(new{kind="ApplicationResetFailed",reason=e.GetType().Name});}}
            session.Close();
        }
        await Task.WhenAll(owned.Select(x=>x.Done.Task));foreach(var session in owned)session.Dispose();sessions.Clear();life.Dispose();
    }
}
