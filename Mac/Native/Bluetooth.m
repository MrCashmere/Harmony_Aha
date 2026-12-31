#include "CommShare.h"
#include <ctype.h>
#include <stdatomic.h>

// All session transitions run on the main queue. A delayed event must match
// the original inquiry, request or channel before it can affect a session.
typedef void (*CSReport)(int64_t owner,int kind,int status,const void *bytes,int length,const char *label);
enum { Device=1, InquiryDone=2, Connected=3, Payload=4, WriteDone=5, Ended=6, Stage=7 };
// For Stage and Ended, the otherwise unused length field carries IOReturn.
enum { WaitingForStop=1, Linking=2, Querying=3, Targeted=4, Opening=5 };
enum { LinkFailed=10, LinkTimeout=11, ServiceTimeout=12, ChannelTimeout=13 };
enum { MaxFrameBytes=1048600, MaxEarlyPackets=64 };
@class CSRadio;
static CSRadio *current;

// IOBluetoothDeviceInquiry.delegate is assign. This receiver never references
// a session and remains valid even when the framework delays -dealloc.
@interface CSInquiryEvents : NSObject<IOBluetoothDeviceInquiryDelegate>
@end
static CSInquiryEvents *inquiryEvents;
static IOBluetoothDeviceInquiry *draining;
static uint64_t drainGeneration;
static uintptr_t nextWrite;

// A timeout may cancel an opening channel before a framework callback is
// delivered. Like the inquiry delegate, this non-owning receiver must outlive
// every operation. The channel identity is checked on the main queue.
@interface CSChannelEvents : NSObject<IOBluetoothRFCOMMChannelDelegate>
@end
static CSChannelEvents *channelEvents;
static _Atomic(size_t) queuedBytes;

// Device requests have no cancellation handle. Keep the callback target alive
// until the framework returns, without retaining the radio, device or client.
// A stale completion cannot be reused by a second query on the same phone.
@interface CSDeviceRequest : NSObject<IOBluetoothDeviceAsyncCallbacks>
@property(nonatomic) BOOL link;
@end
static CSDeviceRequest *targets[16];

@interface CSRadio : NSObject<IOBluetoothRFCOMMChannelDelegate> {
    IOBluetoothDeviceInquiry *inquiry;
    IOBluetoothDevice *peer;
    IOBluetoothSDPUUID *service;
    IOBluetoothRFCOMMChannel *stream;
    CSDeviceRequest *request;
    NSDate *lastUpdate;
    BluetoothRFCOMMChannelID before, channelID;
    NSData *transmitting;
    // RFCOMM data can arrive before isOpen and getMTU agree. Retain the
    // immutable copies already made by the delegate, scoped to this radio.
    NSData *earlyPackets[MaxEarlyPackets];
    size_t earlyCount, earlyBytes;
    uintptr_t generation;
    unsigned step, revision;
    BOOL opened, waiting;
}
@property(nonatomic) int64_t owner;
@property(nonatomic) CSReport report;
- (void)begin:(NSString *)address service:(NSData *)uuid pairedOnly:(BOOL)pairedOnly;
- (void)resume;
- (void)discovered:(IOBluetoothDevice *)device from:(IOBluetoothDeviceInquiry *)sender;
- (void)finished:(IOBluetoothDeviceInquiry *)sender status:(int)status cancel:(BOOL)cancel;
- (void)complete:(CSDeviceRequest *)target device:(IOBluetoothDevice *)device status:(IOReturn)status;
- (void)poll:(unsigned)ticket tick:(unsigned)tick;
- (void)stop:(int)reason;
- (void)send:(NSData *)packet;
- (void)overflow:(IOBluetoothRFCOMMChannel *)channel;
- (void)received:(NSData *)packet from:(IOBluetoothRFCOMMChannel *)channel;
@end

static void CSDetach(IOBluetoothDeviceInquiry *sender) {
    @try { [sender setDelegate:nil]; } @catch(id e) {}
}
static void CSStopComplete(void) {
    CSDetach(draining);
    draining=nil;
    [current resume];
}
@implementation CSInquiryEvents
- (void)deviceInquiryDeviceFound:(IOBluetoothDeviceInquiry *)sender device:(IOBluetoothDevice *)device {
    dispatch_async(dispatch_get_main_queue(),^{ [current discovered:device from:sender]; });
}
- (void)deviceInquiryDeviceNameUpdated:(IOBluetoothDeviceInquiry *)sender device:(IOBluetoothDevice *)device devicesRemaining:(uint32_t)left {
    [self deviceInquiryDeviceFound:sender device:device];
}
- (void)deviceInquiryComplete:(IOBluetoothDeviceInquiry *)sender error:(IOReturn)error aborted:(BOOL)aborted {
    if (!sender) return;
    dispatch_async(dispatch_get_main_queue(),^{
        if (sender==draining) CSStopComplete();
        else [current finished:sender status:(error || aborted)?2:0 cancel:NO];
    });
}
@end

static CSDeviceRequest *CSNewRequest(BOOL link) {
    for (unsigned i=0;i<sizeof(targets)/sizeof(*targets);i++) {
        if (targets[i]) continue;
        CSDeviceRequest *target=[CSDeviceRequest new];
        target.link=link;
        targets[i]=target;
        return target;
    }
    // With no free callback slot we can still use asynchronous SDP with
    // a nil target. Never call openConnection:nil (it would block AppKit).
    return nil;
}
static void CSReleaseRequest(CSDeviceRequest *target) {
    if (!target) return;
    for (unsigned i=0;i<sizeof(targets)/sizeof(*targets);i++) {
        if (targets[i]==target) { targets[i]=nil; return; }
    }
}
@implementation CSDeviceRequest
- (void)remoteNameRequestComplete:(IOBluetoothDevice *)device status:(IOReturn)status {}
- (void)connectionComplete:(IOBluetoothDevice *)device status:(IOReturn)status {
    if (!_link) return;
    dispatch_async(dispatch_get_main_queue(),^{
        CSReleaseRequest(self);
        [current complete:self device:device status:status];
    });
}
- (void)sdpQueryComplete:(IOBluetoothDevice *)device status:(IOReturn)status {
    if (_link) return;
    dispatch_async(dispatch_get_main_queue(),^{
        CSReleaseRequest(self);
        [current complete:self device:device status:status];
    });
}
@end

@implementation CSChannelEvents
- (void)rfcommChannelOpenComplete:(IOBluetoothRFCOMMChannel *)channel status:(IOReturn)status {
    dispatch_async(dispatch_get_main_queue(),^{ [current rfcommChannelOpenComplete:channel status:status]; });
}
- (void)rfcommChannelClosed:(IOBluetoothRFCOMMChannel *)channel {
    dispatch_async(dispatch_get_main_queue(),^{ [current rfcommChannelClosed:channel]; });
}
- (void)rfcommChannelData:(IOBluetoothRFCOMMChannel *)channel data:(void *)bytes length:(size_t)length {
    if (!channel || !bytes || !length) return;
    // IOBluetooth owns bytes only during this call. Bound the amount of data
    // waiting for AppKit independently of the managed transport's limit.
    if (length>MaxFrameBytes || atomic_fetch_add(&queuedBytes,length)>2097152-length) {
        if (length<=MaxFrameBytes) atomic_fetch_sub(&queuedBytes,length);
        dispatch_async(dispatch_get_main_queue(),^{ [current overflow:channel]; });
        return;
    }
    @autoreleasepool {
        NSData *packet=[NSData dataWithBytes:bytes length:length];
        dispatch_async(dispatch_get_main_queue(),^{
            atomic_fetch_sub(&queuedBytes,length);
            if (!packet) [current overflow:channel];
            else [current received:packet from:channel];
        });
    }
}
- (void)rfcommChannelWriteComplete:(IOBluetoothRFCOMMChannel *)channel refcon:(void *)refcon status:(IOReturn)status {
    dispatch_async(dispatch_get_main_queue(),^{
        [current rfcommChannelWriteComplete:channel refcon:refcon status:status];
    });
}
- (void)rfcommChannelWriteComplete:(IOBluetoothRFCOMMChannel *)channel refcon:(void *)refcon status:(IOReturn)status bytesWritten:(size_t)written {
    dispatch_async(dispatch_get_main_queue(),^{
        [current rfcommChannelWriteComplete:channel refcon:refcon status:status bytesWritten:written];
    });
}
@end

// Apple documents colon-separated constructor input. addressString may also
// expose the same address with dashes. Do not accept a different device.
static BOOL CSSameAddress(NSString *left,NSString *right) {
    const char *a=left.UTF8String, *b=right.UTF8String;
    if (!a || !b || strlen(a)!=17 || strlen(b)!=17) return NO;
    for (int i=0;i<17;i++) {
        if (i%3==2) {
            if ((a[i]!='-' && a[i]!=':') || (b[i]!='-' && b[i]!=':')) return NO;
        } else if (!isxdigit((unsigned char)a[i]) || toupper((unsigned char)a[i])!=toupper((unsigned char)b[i])) return NO;
    }
    return YES;
}
static BOOL CSSameDevice(IOBluetoothDevice *a,IOBluetoothDevice *b) {
    return a && b && (a==b || CSSameAddress(a.addressString,b.addressString));
}

@implementation CSRadio
- (void)mark:(unsigned)value status:(IOReturn)status {
    step=value;
    revision++;
    _report(_owner,Stage,value,NULL,status,NULL);
}
- (void)retireInquiry:(BOOL)cancel {
    if (!inquiry) return;
    if (!cancel) {
        CSDetach(inquiry);
        inquiry=nil;
        return;
    }
    // stop requests cancellation. deviceInquiryComplete confirms the radio
    // is idle. Transfer ownership to the stateless receiver during this gap.
    draining=inquiry;
    inquiry=nil;
    uint64_t ticket=++drainGeneration;
    IOReturn rc=-1;
    @try { rc=[draining stop]; } @catch(id e) {}
    if (rc!=0) { CSStopComplete(); return; }
    // Some systems never deliver the final notification. Bound the wait and
    // release the inquiry even if no new operation is started.
    CSRadioAfter(2500,^{
        if (draining && ticket==drainGeneration) CSStopComplete();
    });
}
- (void)stop:(int)reason status:(IOReturn)status {
    if (self!=current) return;
    CSRadio *keepAlive __attribute__((objc_precise_lifetime))=self;
    current=nil;
    [self retireInquiry:YES];
    request=nil;
    while (earlyCount) earlyPackets[--earlyCount]=nil;
    earlyBytes=0;
    if (stream) {
        @try { [stream setDelegate:nil]; } @catch(id e) {}
        @try { [stream closeChannel]; } @catch(id e) {}
        stream=nil;
    }
    transmitting=nil;
    peer=nil;
    if (reason) keepAlive.report(keepAlive.owner,Ended,reason,NULL,status,NULL);
}
- (void)stop:(int)reason { [self stop:reason status:0]; }
- (void)found:(IOBluetoothDevice *)d {
    if (self!=current) return;
    NSString *address __attribute__((objc_precise_lifetime))=d.addressString;
    if (!address) return;
    NSString *name __attribute__((objc_precise_lifetime))=d.name;
    _report(_owner,Device,[d isPaired],address.UTF8String,0,name.UTF8String);
}
- (void)begin:(NSString *)address service:(NSData *)uuid pairedOnly:(BOOL)pairedOnly {
    @try {
        if (!address) {
            NSArray *list=[IOBluetoothDevice pairedDevices];
            for (NSUInteger i=0;i<list.count;i++) [self found:[list objectAtIndex:i]];
            if (pairedOnly) { [self finished:nil status:0 cancel:NO]; return; }
        } else {
            peer=[IOBluetoothDevice deviceWithAddressString:address];
            service=[IOBluetoothSDPUUID uuidWithBytes:(void *)uuid.bytes length:(unsigned int)uuid.length];
            if (!peer || !service || !CSSameAddress(peer.addressString,address)) { [self stop:3]; return; }
        }
        waiting=YES;
        if (draining) {
            if (peer) [self mark:WaitingForStop status:0];
            return;
        }
        [self resume];
    } @catch(id e) { [self stop:8]; }
}
- (void)startInquiry {
    if (!inquiryEvents) inquiryEvents=[CSInquiryEvents new];
    inquiry=[IOBluetoothDeviceInquiry inquiryWithDelegate:inquiryEvents];
    [inquiry setInquiryLength:8];
    [inquiry setUpdateNewDeviceNames:YES];
    IOReturn rc=[inquiry start];
    if (!inquiry || rc!=0) {
        [self retireInquiry:NO];
        [self stop:2 status:rc];
        return;
    }
    // Do not let remote name updates hold the radio indefinitely. Keep the
    // devices found so far and stop through the same cancellation barrier.
    int64_t owner=_owner;
    CSRadioAfter(12000,^{
        if (current.owner==owner) [current finishSlowInquiry];
    });
}
- (void)finishSlowInquiry {
    if (self!=current || !inquiry) return;
    @try {
        NSArray *found=[inquiry foundDevices];
        for (NSUInteger i=0;i<found.count;i++) [self found:[found objectAtIndex:i]];
    } @catch(id e) {}
    [self finished:inquiry status:2 cancel:YES];
}
- (void)discovered:(IOBluetoothDevice *)device from:(IOBluetoothDeviceInquiry *)sender {
    @try { if (sender && sender==inquiry) [self found:device]; } @catch(id e) {}
}
- (void)finished:(IOBluetoothDeviceInquiry *)sender status:(int)status cancel:(BOOL)cancel {
    if (self!=current || sender!=inquiry) return;
    CSReport callback=_report;
    int64_t owner=_owner;
    [self retireInquiry:cancel];
    [self stop:0];
    callback(owner,InquiryDone,status,NULL,0,NULL);
}
- (void)watch:(unsigned)tick {
    int64_t owner=_owner;
    unsigned ticket=revision;
    CSRadioAfter(250,^{
        if (current.owner==owner) [current poll:ticket tick:tick];
    });
}
- (void)resume {
    if (!waiting || self!=current || draining) return;
    waiting=NO;
    @try {
        if (!peer) { [self startInquiry]; return; }
        if ([peer isConnected]) { [self query:NO status:0]; return; }
        [self mark:Linking status:0];
        request=CSNewRequest(YES);
        if (!request) { [self query:NO status:0]; return; }
        IOReturn rc=[peer openConnection:request];
        if (rc) {
            CSReleaseRequest(request);
            request=nil;
            // A connection can appear between isConnected and openConnection.
            // SDP also opens the baseband link when the OS manages it.
            [self query:NO status:rc];
        } else [self watch:1];
    } @catch(id e) { [self stop:8]; }
}
- (BluetoothRFCOMMChannelID)serviceChannel {
    IOBluetoothSDPServiceRecord *record=[peer getServiceRecordForUUID:service];
    BluetoothRFCOMMChannelID number=0;
    if (!record || [record getRFCOMMChannelID:&number]!=0 || number<1 || number>30) return 0;
    return number;
}
- (void)query:(BOOL)targeted status:(IOReturn)status {
    if (self!=current || stream) return;
    [self mark:targeted?Targeted:Querying status:status];
    lastUpdate=[peer getLastServicesUpdate];
    before=[self serviceChannel];
    request=CSNewRequest(NO);
    // Standard SDP also refreshes the device's service cache. If the device
    // omits the service, ask for this UUID explicitly, once. Only a valid
    // matching service record can supply the RFCOMM channel.
    IOReturn rc=targeted ? [peer performSDPQuery:request uuids:@[service]] : [peer performSDPQuery:request];
    if (rc) {
        CSReleaseRequest(request);
        request=nil;
        if (!targeted) [self query:YES status:rc];
        else [self stop:3 status:rc];
    } else [self watch:1];
}
- (void)complete:(CSDeviceRequest *)target device:(IOBluetoothDevice *)device status:(IOReturn)status {
    if (self!=current || target!=request || opened || stream) return;
    @try {
        if (!CSSameDevice(device,peer)) { [self stop:step==Linking?LinkFailed:3 status:status]; return; }
        request=nil;
        if (step==Linking) {
            if (status && ![peer isConnected]) { [self stop:LinkFailed status:status]; return; }
            [self query:NO status:status];
            return;
        }
        BluetoothRFCOMMChannelID number=status ? 0 : [self serviceChannel];
        if (number) [self openChannel:number];
        else if (step==Querying) [self query:YES status:status];
        else [self stop:status?3:4 status:status];
    } @catch(id e) { [self stop:8]; }
}
- (void)poll:(unsigned)ticket tick:(unsigned)tick {
    if (self!=current || ticket!=revision || opened) return;
    @try {
        if (step==Linking) {
            if ([peer isConnected]) { [self query:NO status:0]; return; }
            if (tick>=40) { [self stop:LinkTimeout]; return; }
        } else if (step==Querying || step==Targeted) {
            // A service refresh can reach the device object before, or in
            // place of, its callback. Never guess ports or use another UUID.
            NSDate *updated=[peer getLastServicesUpdate];
            BOOL changed=updated && (!lastUpdate || ![lastUpdate isEqualToDate:updated]);
            BluetoothRFCOMMChannelID number=[self serviceChannel];
            BOOL recent=updated && [updated timeIntervalSinceNow]>=-60 && [updated timeIntervalSinceNow]<=0;
            if (number && [peer isConnected] && (changed || before!=number ||
                (tick>=8 && recent && [peer isPaired]))) {
                [self openChannel:number];
                return;
            }
            if (tick>=32) {
                // One bounded UUID-specific attempt, even when the first
                // request never returned. Its target is a different token.
                if (step==Querying && [peer isConnected]) [self query:YES status:0];
                else [self stop:changed?4:ServiceTimeout];
                return;
            }
        } else if (step==Opening) {
            [self checkChannel];
            if (self!=current || opened) return;
            if (tick>=40) { [self stop:ChannelTimeout]; return; }
        } else return;
        [self watch:tick+1];
    } @catch(id e) { [self stop:8]; }
}
- (void)openChannel:(BluetoothRFCOMMChannelID)number {
    if (self!=current || stream || opened) return;
    if (!channelEvents) channelEvents=[CSChannelEvents new];
    request=nil;
    channelID=number;
    [self mark:Opening status:0];
    IOBluetoothRFCOMMChannel *pending=nil;
    IOReturn rc=[peer openRFCOMMChannelAsync:&pending withChannelID:number delegate:channelEvents];
    if (self!=current) return;
    if (rc || !pending || (stream && stream!=pending)) { [self stop:5 status:rc]; return; }
    stream=pending;
    // An existing channel may be returned already open without a new event.
    if (stream.delegate!=channelEvents) {
        if (stream.delegate) { stream=nil; [self stop:9]; return; }
        rc=[stream setDelegate:channelEvents];
        if (rc) { [self stop:5 status:rc]; return; }
    }
    [self checkChannel];
    if (self==current && !opened) [self watch:1];
}
- (void)checkChannel {
    if (self!=current || opened || ![stream isOpen]) return;
    unsigned short mtu=[stream getMTU];
    if (!mtu) return;
    if (stream.delegate!=channelEvents || [stream getChannelID]!=channelID || !CSSameDevice([stream getDevice],peer)) {
        [self stop:5]; return;
    }
    opened=YES;
    NSString *local __attribute__((objc_precise_lifetime))=[[IOBluetoothHostController defaultController] addressAsString];
    _report(_owner,Connected,mtu,NULL,0,local.UTF8String);
    // Deliver only after the delegate, peer, channel number and MTU have
    // all been checked, and after the managed stream has been published.
    for (size_t i=0;i<earlyCount;i++) {
        NSData *packet=earlyPackets[i];
        _report(_owner,Payload,0,packet.bytes,(int)packet.length,NULL);
        earlyPackets[i]=nil;
    }
    earlyCount=earlyBytes=0;
}
- (void)rfcommChannelOpenComplete:(IOBluetoothRFCOMMChannel *)channel status:(IOReturn)status {
    if (self!=current || step!=Opening || opened || !channel || stream!=channel) return;
    @try {
        if (status) { [self stop:5 status:status]; return; }
        [self checkChannel];
    } @catch(id e) { [self stop:8]; }
}
- (void)overflow:(IOBluetoothRFCOMMChannel *)channel {
    if (self==current && channel==stream) [self stop:6];
}
- (void)received:(NSData *)packet from:(IOBluetoothRFCOMMChannel *)channel {
    if (self!=current || channel!=stream || !packet.length) return;
    if (!opened) {
        @try { [self checkChannel]; } @catch(id e) { [self stop:8]; return; }
        if (self!=current) return;
        if (!opened) {
            if (step!=Opening || earlyCount>=MaxEarlyPackets || packet.length>MaxFrameBytes-earlyBytes) {
                [self stop:5];
                return;
            }
            earlyPackets[earlyCount++]=packet;
            earlyBytes+=packet.length;
            return;
        }
    }
    _report(_owner,Payload,0,packet.bytes,(int)packet.length,NULL);
}
- (void)rfcommChannelClosed:(IOBluetoothRFCOMMChannel *)channel {
    if (self==current && channel==stream) {
        @try { [channel setDelegate:nil]; } @catch(id e) {}
        stream=nil;
        [self stop:opened?6:5];
    }
}
- (void)send:(NSData *)packet {
    if (self!=current) return;
    @try {
        if (!opened || transmitting || !packet.length || packet.length>[stream getMTU]) { [self stop:7]; return; }
        transmitting=packet;
        generation=++nextWrite;
        IOReturn rc=[stream writeAsync:(void *)packet.bytes length:(unsigned short)packet.length refcon:(void *)generation];
        if (rc) [self stop:7 status:rc];
    } @catch(id e) { [self stop:8]; }
}
- (void)rfcommChannelWriteComplete:(IOBluetoothRFCOMMChannel *)channel refcon:(void *)refcon status:(IOReturn)status {
    if (self!=current || channel!=stream || !transmitting || (uintptr_t)refcon!=generation) return;
    transmitting=nil;
    if (status) [self stop:7 status:status];
    else _report(_owner,WriteDone,0,NULL,0,NULL);
}
- (void)rfcommChannelWriteComplete:(IOBluetoothRFCOMMChannel *)channel refcon:(void *)refcon status:(IOReturn)status bytesWritten:(size_t)written {
    if (self!=current || channel!=stream || !transmitting || (uintptr_t)refcon!=generation) return;
    if (written!=transmitting.length) { [self stop:7]; return; }
    [self rfcommChannelWriteComplete:channel refcon:refcon status:status];
}
@end

static void CSStart(int64_t owner,const char *address,const uint8_t *service,CSReport report,BOOL pairedOnly) {
    @autoreleasepool {
        NSString *label=address ? @(address) : nil;
        NSData *uuid=service ? [NSData dataWithBytes:service length:16] : nil;
        dispatch_async(dispatch_get_main_queue(),^{
            if (current) { report(owner,Ended,9,NULL,0,NULL); return; }
            current=[CSRadio new];
            current.report=report;
            current.owner=owner;
            [current begin:label service:uuid pairedOnly:pairedOnly];
        });
    }
}
CS_API void cs_bt_start(int64_t owner,const char *address,const uint8_t *service,CSReport report) {
    CSStart(owner,address,service,report,NO);
}
CS_API void cs_bt_paired(int64_t owner,CSReport report) {
    CSStart(owner,NULL,NULL,report,YES);
}
CS_API void cs_bt_write(int64_t owner,const uint8_t *data,int length) {
    if (!data || length<=0 || length>65535) return;
    @autoreleasepool {
        NSData *packet=[NSData dataWithBytes:data length:(NSUInteger)length];
        dispatch_async(dispatch_get_main_queue(),^{
            if (current.owner==owner) [current send:packet];
        });
    }
}
CS_API void cs_bt_stop(int64_t owner) {
    dispatch_async(dispatch_get_main_queue(),^{
        if (current.owner==owner) [current stop:0];
    });
}
