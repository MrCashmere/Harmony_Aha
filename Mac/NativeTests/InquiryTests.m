// Tests for Native/Bluetooth.m. An assign delegate is tracked separately with
// a weak reference so we can detect a stale pointer without dereferencing it.
#import "CommShare.h"
#include <assert.h>
#include <pthread.h>
#include <stdio.h>

static CSTask jobs[32];
static unsigned readAt, writeAt;
// Managed continuations may enqueue cancellation from a thread-pool thread.
static pthread_mutex_t lock=PTHREAD_MUTEX_INITIALIZER;
// The caller owns the block for the duration of each call. Only the strong
// queue or timer slot needs to copy it. With optimized ARM64 code, libobjc2
// can otherwise copy a stack block once more while retaining the parameter.
void CSEnqueue(void *queue,CSTask __unsafe_unretained block) {
    pthread_mutex_lock(&lock);
    assert(writeAt-readAt<32);
    jobs[writeAt++%32]=block;
    pthread_mutex_unlock(&lock);
}
static void drain(void) {
    for (;;) {
        @autoreleasepool {
            pthread_mutex_lock(&lock);
            if (readAt==writeAt) {
                pthread_mutex_unlock(&lock);
                return;
            }
            unsigned i=readAt++%32;
            CSTask next=jobs[i];
            jobs[i]=nil;
            pthread_mutex_unlock(&lock);
            next();
        }
    }
}

// The same deadlines as the production bridge, driven by a virtual clock.
static CSTask timers[64];
static uint64_t deadlines[64], now;
void CSRadioAfter(unsigned milliseconds,CSTask __unsafe_unretained block) {
    for (int i=0;i<64;i++) if (!timers[i]) {
        timers[i]=block;
        deadlines[i]=now+milliseconds;
        return;
    }
    assert(0 && "Too many outstanding timers");
}
static void advance(unsigned milliseconds) {
    uint64_t until=now+milliseconds;
    drain();
    for (;;) {
        int next=-1;
        for (int i=0;i<64;i++) if (timers[i] && deadlines[i]<=until &&
            (next<0 || deadlines[i]<deadlines[next])) next=i;
        if (next<0) break;
        now=deadlines[next];
        CSEnqueue(NULL,timers[next]);
        timers[next]=nil;
        drain();
    }
    now=until;
}
static IOBluetoothDeviceInquiry *heldBySystem;
static __weak id<IOBluetoothDeviceInquiryDelegate> receiver;
static unsigned created, disposed, attachedAtDisposal, staleAtDisposal, stops, detaches;
static BOOL failedStart, noInquiry, synchronousFinish, failDetach, includePaired;
static IOBluetoothDevice *phone;
static __weak id<IOBluetoothDeviceAsyncCallbacks> sdp;
static __weak id<IOBluetoothRFCOMMChannelDelegate> channelDelegate;
static IOBluetoothRFCOMMChannel *channel;
static unsigned channelCloses, channelDetaches;
static BOOL delayStop, linkUp=YES, servicePresent=YES, channelOpen, arrivesOpen;
static unsigned short maxPacket=512;
static unsigned linkRequests, serviceQueries, targetedQueries, channelRequests;
static IOReturn linkResult, serviceResult, targetedResult, openResult;
static __weak id<IOBluetoothDeviceAsyncCallbacks> linkTarget;
static NSDate *lastRefresh;
static BluetoothRFCOMMChannelID serviceNumber=7, actualNumber=7;

@implementation IOBluetoothDeviceInquiry {
    uintptr_t assigned;
    __weak id watched;
    BOOL stopped;
}
+ (instancetype)inquiryWithDelegate:(id)delegate {
    if (noInquiry) return nil;
    created++;
    heldBySystem=[self new];
    [heldBySystem setDelegate:delegate];
    receiver=delegate;
    return heldBySystem;
}
- (void)setDelegate:(id)delegate {
    if (!delegate) {
        assert(assigned);
        if (failDetach) @throw [NSObject new];
        detaches++;
    }
    assigned=(uintptr_t)(__bridge void *)delegate;
    watched=delegate;
}
- (void)setInquiryLength:(unsigned char)length { assert(length>0); }
- (void)setUpdateNewDeviceNames:(BOOL)enabled { assert(enabled); }
- (NSArray *)foundDevices { return @[phone]; }
- (IOReturn)start {
    assert(assigned && watched);
    if (synchronousFinish) [receiver deviceInquiryComplete:self error:0 aborted:NO];
    return failedStart?-1:0;
}
- (IOReturn)stop {
    assert(!stopped && assigned && watched);
    stopped=YES;
    stops++;
    if (!delayStop) [receiver deviceInquiryComplete:self error:0 aborted:YES];
    return 0;
}
- (void)dealloc {
    disposed++;
    if (assigned) {
        attachedAtDisposal++;
        if (!watched) staleAtDisposal++;
    }
}
@end

@implementation IOBluetoothDevice
+ (NSArray *)pairedDevices { return includePaired?@[phone]:nil; }
+ (instancetype)deviceWithAddressString:(NSString *)address {
    assert(!strcmp(address.UTF8String,"02:11:22:33:44:55"));
    return phone;
}
- (NSString *)addressString { return [NSString stringWithUTF8String:"02-11-22-33-44-55"]; }
- (NSString *)name { return [NSString stringWithUTF8String:"Phone"]; }
- (BOOL)isPaired { return includePaired; }
- (BOOL)isConnected { return linkUp; }
- (IOReturn)openConnection:(id)target {
    assert(target);
    linkRequests++;
    linkTarget=target;
    return linkResult;
}
- (NSDate *)getLastServicesUpdate { return lastRefresh; }
- (IOReturn)performSDPQuery:(id)target {
    serviceQueries++;
    sdp=target;
    return serviceResult;
}
- (IOReturn)performSDPQuery:(id)target uuids:(NSArray *)uuids {
    assert(uuids.count==1);
    targetedQueries++;
    sdp=target;
    return targetedResult;
}
- (IOBluetoothSDPServiceRecord *)getServiceRecordForUUID:(IOBluetoothSDPUUID *)uuid {
    assert(uuid);
    return servicePresent?[IOBluetoothSDPServiceRecord new]:nil;
}
- (IOReturn)openRFCOMMChannelAsync:(IOBluetoothRFCOMMChannel **)outChannel withChannelID:(BluetoothRFCOMMChannelID)number delegate:(id)delegate {
    assert(number==7);
    channelRequests++;
    if (openResult) return openResult;
    channelOpen=arrivesOpen;
    channel=[IOBluetoothRFCOMMChannel new];
    *outChannel=channel;
    [channel setDelegate:delegate];
    return 0;
}
@end
@implementation IOBluetoothSDPUUID
+ (instancetype)uuidWithBytes:(void *)bytes length:(unsigned int)length {
    assert(bytes && length==16);
#ifdef CS_MANAGED_TEST
    const uint8_t expected[]={0x8c,0xe2,0x55,0xc0,0x20,0x0a,0x11,0xe0,0xac,0x64,0x08,0x00,0x20,0x0c,0x9a,0x66};
    assert(!memcmp(bytes,expected,sizeof(expected)));
#endif
    return [self new];
}
@end
@implementation IOBluetoothSDPServiceRecord
- (IOReturn)getRFCOMMChannelID:(BluetoothRFCOMMChannelID *)value { *value=serviceNumber; return 0; }
@end
@implementation IOBluetoothHostController
+ (instancetype)defaultController { return nil; }
- (NSString *)addressAsString { return nil; }
- (unsigned int)powerState { return 1; }
@end
@implementation IOBluetoothRFCOMMChannel
- (id)delegate { return channelDelegate; }
- (IOBluetoothDevice *)getDevice { return phone; }
- (BluetoothRFCOMMChannelID)getChannelID { return actualNumber; }
- (IOReturn)closeChannel { assert(!channelDelegate); channelCloses++; return 0; }
- (IOReturn)setDelegate:(id)delegate {
    if (!delegate) channelDetaches++;
    channelDelegate=delegate;
    return 0;
}
- (IOReturn)writeAsync:(void *)data length:(unsigned short)length refcon:(void *)refcon {
#ifdef CS_MANAGED_TEST
    [channelDelegate rfcommChannelData:self data:data length:length];
#else
    assert(data && length==4);
#endif
    [channelDelegate rfcommChannelWriteComplete:self refcon:refcon status:0 bytesWritten:length];
    return 0;
}
- (unsigned short)getMTU { return maxPacket; }
- (BOOL)isOpen { return channelOpen; }
@end
static void replySDP(IOReturn status) {
    assert(sdp);
    [sdp sdpQueryComplete:phone status:status];
    drain();
}
static void replyOpen(void) {
    assert(channelDelegate);
    channelOpen=YES;
    [channelDelegate rfcommChannelOpenComplete:channel status:0];
    drain();
}

#ifdef CS_MANAGED_TEST
// Loaded only by the separate .NET integration test process. The test drives
// the framework callbacks while C# calls the same exports as the Mac app.
int cs_permission(int kind,int request) { assert(kind==1); return 1; }
enum { Pump, ListPaired, CompleteScan, FreeInquiry, Connect, VerifyClosed,
       HoldStop, AfterStop, ExistingChannel, StallLink, StallService, StallChannel, RejectChannel, EarlyData };
unsigned cs_fixture_step(int command) {
    @autoreleasepool {
        if (!phone) phone=[IOBluetoothDevice new];
        includePaired=command==ListPaired;
        if (command==StallLink) linkUp=NO;
        if (command==HoldStop) delayStop=YES;
        drain();
        if (command==CompleteScan) {
            assert(receiver && heldBySystem);
            [receiver deviceInquiryDeviceFound:heldBySystem device:phone];
            [receiver deviceInquiryDeviceNameUpdated:heldBySystem device:phone devicesRemaining:0];
            [receiver deviceInquiryComplete:heldBySystem error:0 aborted:NO];
        } else if (command==FreeInquiry) {
            assert(heldBySystem && receiver);
            [receiver deviceInquiryComplete:heldBySystem error:-1 aborted:YES];
            heldBySystem=nil;
            delayStop=NO;
        } else if (command==Connect) {
            replySDP(0);
            replyOpen();
        } else if (command==VerifyClosed) {
            assert(channel && !channelDelegate && channelCloses && channelCloses==channelDetaches);
            channel=nil;
            phone=nil;
            advance(15000);
        } else if (command==AfterStop) {
            assert(delayStop && heldBySystem);
            advance(900);
        } else if (command==ExistingChannel) {
            arrivesOpen=YES;
            replySDP(0);
            arrivesOpen=NO;
        } else if (command==StallLink) {
            advance(10000);
            linkUp=YES;
            [linkTarget connectionComplete:phone status:0];
        } else if (command==StallService) {
            __weak id<IOBluetoothDeviceAsyncCallbacks> first=sdp;
            advance(8000);
            assert(first && first!=sdp);
            [first sdpQueryComplete:phone status:-1];
            advance(8000);
            replySDP(0);
        } else if (command==StallChannel) {
            replySDP(0);
            advance(10000);
        } else if (command==RejectChannel) {
            replySDP(0);
            [channelDelegate rfcommChannelOpenComplete:channel status:(IOReturn)0xe00002bc];
        } else if (command==EarlyData) {
            replySDP(0);
            uint8_t message[]={
                0xce,0xfa,0xbe,0xba, 13,0,0,0, 11,0,0,0,0,0,0,0,
                0,0,0,0, 4,0,0,0, 't','e','s','t'
            };
            [channelDelegate rfcommChannelData:channel data:message length:5];
            drain();
            maxPacket=0;
            replyOpen();
            [channelDelegate rfcommChannelData:channel data:message+5 length:16];
            drain();
            maxPacket=512;
            [channelDelegate rfcommChannelData:channel data:message+21 length:sizeof(message)-21];
            memset(message,0,sizeof(message));
            drain();
            replyOpen();
        }
        drain();
    }
    if (command==FreeInquiry) assert(created==disposed && created==detaches && !attachedAtDisposal);
    return created;
}
#else
enum { Found=1, Done=2, Connected=3, WriteDone=5, Ended=6 };
typedef struct { int64_t owner; int kind,status,code; } Event;
static Event events[16];
static int count, stage, stageCode, firstByte;
static void observe(int64_t owner,int kind,int status,const void *bytes,int length,const char *label) {
    if (kind==7) { stage=status; stageCode=length; return; }
    if (kind==4 && bytes && length>0) firstByte=*(const uint8_t *)bytes;
    assert(count<16);
    if (kind==Found) {
        assert(bytes && !strcmp(bytes,"02-11-22-33-44-55"));
        assert(label && !strcmp(label,"Phone"));
    }
    events[count++]=(Event){owner,kind,status,length};
}
static void expect(int index,int64_t owner,int kind,int status) {
    assert(count>index && events[index].owner==owner && events[index].kind==kind && events[index].status==status);
}
static void search(int64_t owner) {
    count=0;
    cs_bt_start(owner,NULL,NULL,observe);
    drain();
}
static void finish(int error,BOOL aborted) {
    assert(receiver && heldBySystem);
    [receiver deviceInquiryComplete:heldBySystem error:error aborted:aborted];
    drain();
}
static void releaseSystemHold(void) {
    unsigned before=disposed;
    @autoreleasepool { heldBySystem=nil; drain(); }
    assert(disposed==before+1);
    assert(!attachedAtDisposal && !staleAtDisposal);
}
static void completeNormally(void) {
    search(1);
    [receiver deviceInquiryDeviceFound:heldBySystem device:phone];
    [receiver deviceInquiryDeviceNameUpdated:heldBySystem device:phone devicesRemaining:0];
    finish(0,NO);
    expect(0,1,Found,0);
    expect(1,1,Found,0);
    expect(2,1,Done,0);
    assert(count==3 && detaches==1 && stops==0 && disposed==0);
    // The framework's block releases the sender after the operation ended.
    releaseSystemHold();
    puts("PASS  Native / delayed disposal after discovery and name update");
}
static void abortAndFail(void) {
    search(2);
    finish(0,YES);
    expect(0,2,Done,2);
    releaseSystemHold();
    search(3);
    finish(-1,NO);
    expect(0,3,Done,2);
    releaseSystemHold();
    failedStart=YES;
    search(4);
    failedStart=NO;
    expect(0,4,Ended,2);
    releaseSystemHold();
    noInquiry=YES;
    search(5);
    noInquiry=NO;
    expect(0,5,Ended,2);
    synchronousFinish=YES;
    search(6);
    synchronousFinish=NO;
    expect(0,6,Done,0);
    releaseSystemHold();
    puts("PASS  Native / abort, error, start failure, missing inquiry and immediate completion");
}
static void cancelAndRetry(void) {
    search(7);
    unsigned before=stops;
    IOBluetoothDeviceInquiry *old=heldBySystem;
    __weak id<IOBluetoothDeviceInquiryDelegate> target=receiver;
    cs_bt_stop(7);
    cs_bt_stop(7);
    cs_bt_start(8,NULL,NULL,observe);
    [target deviceInquiryComplete:old error:0 aborted:YES];
    drain();
    assert(stops==before+1 && target && count==0 && old!=heldBySystem);
    [target deviceInquiryDeviceFound:old device:phone];
    [target deviceInquiryDeviceNameUpdated:old device:phone devicesRemaining:0];
    [target deviceInquiryComplete:old error:0 aborted:NO];
    cs_bt_stop(7);
    old=nil;
    drain();
    assert(!count);
    [receiver deviceInquiryComplete:heldBySystem error:0 aborted:NO];
    [receiver deviceInquiryComplete:heldBySystem error:-1 aborted:YES];
    cs_bt_stop(8);
    drain();
    expect(0,8,Done,0);
    assert(count==1);
    releaseSystemHold();
    puts("PASS  Native / cancelled, queued, duplicate and out-of-order callbacks across retries");
}
static void pairedDevices(void) {
    unsigned before=created;
    count=0;
    cs_bt_paired(9,observe);
    drain();
    assert(count==1);
    expect(0,9,Done,0);
    includePaired=YES;
    cs_bt_paired(10,observe);
    drain();
    expect(1,10,Found,1);
    expect(2,10,Done,0);
    assert(count==3 && created==before);
    search(11);
    expect(0,11,Found,1);
    cs_bt_paired(12,observe);
    drain();
    expect(1,12,Ended,9);
    finish(0,NO);
    expect(2,11,Done,0);
    includePaired=NO;
    releaseSystemHold();
    puts("PASS  Native / paired list without inquiry, empty list and concurrent request");
}
static void immediateConnection(BOOL remoteClose) {
    search(13);
    finish(0,NO);
    uint8_t uuid[16]={1};
    cs_bt_start(14,"02:11:22:33:44:55",uuid,observe);
    drain();
    assert(sdp);
    [receiver deviceInquiryComplete:heldBySystem error:0 aborted:YES];
    releaseSystemHold();
    assert(count==1);
    replySDP(0);
    replyOpen();
    expect(1,14,Connected,512);
    cs_bt_write(14,uuid,4);
    drain();
    expect(2,14,WriteDone,0);
    unsigned closed=channelCloses, detached=channelDetaches;
    if (remoteClose) {
        [channelDelegate rfcommChannelClosed:channel];
        drain();
        expect(3,14,Ended,6);
    }
    cs_bt_stop(14);
    drain();
    assert(!channelDelegate && channelDetaches==detached+1);
    assert(channelCloses==closed+(remoteClose?0:1));
    channel=nil;
    puts(remoteClose?"PASS  Native / immediate pairing and remote close":"PASS  Native / immediate pairing and local close");
}
static void connectPhone(int64_t owner) {
    uint8_t uuid[16]={1};
    count=stage=stageCode=0;
    cs_bt_start(owner,"02:11:22:33:44:55",uuid,observe);
    drain();
}
static void disconnectPhone(int64_t owner) {
    cs_bt_stop(owner);
    drain();
    assert(!channelDelegate);
    channel=nil;
    advance(15000);
}
static void slowScanAndHandoff(void) {
    search(31);
    advance(11999);
    assert(!count);
    advance(1);
    expect(0,31,Found,0);
    expect(1,31,Done,2);
    releaseSystemHold();
    puts("PASS  Native / stalled name update keeps results and ends at the search deadline");

    search(32);
    advance(10283);
    delayStop=YES;
    cs_bt_stop(32);
    advance(900);
    unsigned queries=serviceQueries;
    connectPhone(33);
    assert(!count && stage==1 && serviceQueries==queries);
    advance(500);
    assert(serviceQueries==queries);
    finish(0,YES);
    assert(stage==3 && serviceQueries==queries+1);
    delayStop=NO;
    releaseSystemHold();
    replySDP(0);
    replyOpen();
    expect(0,33,Connected,512);
    disconnectPhone(33);
    puts("PASS  Native / stop search then pair 900 ms later waits for macOS completion");

    search(34);
    delayStop=YES;
    cs_bt_stop(34);
    connectPhone(35);
    assert(stage==1);
    cs_bt_stop(35);
    advance(2499);
    connectPhone(36);
    assert(stage==1);
    advance(1);
    assert(stage==3 && serviceQueries==queries+2);
    finish(0,YES);
    releaseSystemHold();
    assert(!count);
    replySDP(0);
    replyOpen();
    expect(0,36,Connected,512);
    disconnectPhone(36);
    delayStop=NO;
    puts("PASS  Native / lost stop acknowledgement, cancelled waiter and late callback isolation");
}
static void stateBeforeCallbacks(void) {
    linkUp=NO;
    servicePresent=NO;
    connectPhone(40);
    assert(stage==2 && linkTarget);
    linkUp=YES;
    advance(250);
    assert(stage==3 && sdp);
    [linkTarget connectionComplete:phone status:-1];
    drain();
    assert(!count && stage==3);
    servicePresent=YES;
    advance(250);
    assert(stage==5 && channelDelegate && !count);
    // Polling accepted the matching record. Its missing completion must no
    // longer affect the channel or release the new request on another retry.
    replySDP(-1);
    maxPacket=0;
    channelOpen=YES;
    advance(250);
    assert(!count);
    maxPacket=512;
    advance(250);
    expect(0,40,Connected,512);
    replyOpen();
    assert(count==1);
    disconnectPhone(40);
    puts("PASS  Native / lost link, SDP and channel notifications, late errors and delayed MTU");

    arrivesOpen=YES;
    connectPhone(41);
    replySDP(0);
    expect(0,41,Connected,512);
    replyOpen();
    assert(count==1);
    disconnectPhone(41);
    arrivesOpen=NO;
    puts("PASS  Native / existing open channel completes once without a second notification");
}
static void perStepFailures(void) {
    linkUp=NO;
    connectPhone(42);
    advance(9999);
    assert(!count && stage==2);
    advance(1);
    expect(0,42,Ended,11);
    [linkTarget connectionComplete:phone status:0];
    drain();
    assert(count==1);
    connectPhone(43);
    [linkTarget connectionComplete:phone status:-19];
    drain();
    expect(0,43,Ended,10);
    assert(events[0].code==-19);
    linkUp=YES;
    connectPhone(44);
    __weak id<IOBluetoothDeviceAsyncCallbacks> first=sdp;
    advance(8000);
    assert(stage==4 && !count && first && first!=sdp);
    [first sdpQueryComplete:phone status:0];
    advance(8000);
    expect(0,44,Ended,12);
    replySDP(0);
    assert(count==1);
    connectPhone(45);
    replySDP(0);
    advance(10000);
    expect(0,45,Ended,13);
    assert(!channelDelegate);
    channel=nil;
    puts("PASS  Native / link, service and channel deadlines have independent error codes");

    linkResult=-5;
    linkUp=NO;
    connectPhone(46);
    linkUp=YES;
    linkResult=0;
    assert(stage==3 && stageCode==-5);
    replySDP(0);
    replyOpen();
    expect(0,46,Connected,512);
    disconnectPhone(46);
    puts("PASS  Native / system-managed SDP can establish a link after immediate open rejection");
}
static void serviceRecovery(void) {
    servicePresent=NO;
    unsigned probes=targetedQueries;
    connectPhone(50);
    replySDP(0);
    assert(stage==4 && targetedQueries==probes+1 && !count);
    servicePresent=YES;
    replySDP(0);
    replyOpen();
    expect(0,50,Connected,512);
    disconnectPhone(50);
    serviceResult=-3;
    targetedResult=-4;
    connectPhone(51);
    expect(0,51,Ended,3);
    assert(stageCode==-3 && events[0].code==-4 && targetedQueries==probes+2);
    serviceResult=targetedResult=0;
    puts("PASS  Native / one UUID-specific retry for omitted records or rejected service query");

    unsigned oldChannels=channelRequests;
    serviceNumber=31;
    connectPhone(52);
    replySDP(0);
    serviceNumber=0;
    replySDP(0);
    expect(0,52,Ended,4);
    assert(channelRequests==oldChannels);
    serviceNumber=7;
    actualNumber=8;
    connectPhone(53);
    replySDP(0);
    replyOpen();
    expect(0,53,Ended,5);
    assert(!channelDelegate);
    actualNumber=7;
    openResult=-123;
    connectPhone(54);
    replySDP(0);
    expect(0,54,Ended,5);
    assert(events[0].code==-123);
    openResult=0;
    channel=nil;
    puts("PASS  Native / refuse unknown or mismatched channels and retain native status");
}
static void cachedRecords(void) {
    lastRefresh=[NSDate new];
    includePaired=YES;
    connectPhone(55);
    advance(1999);
    assert(!count && stage==3);
    advance(1);
    assert(stage==5);
    replySDP(0);
    replyOpen();
    expect(0,55,Connected,512);
    disconnectPhone(55);
    includePaired=NO;
    connectPhone(56);
    __weak id<IOBluetoothDeviceAsyncCallbacks> pending=sdp;
    advance(16000);
    [pending sdpQueryComplete:phone status:0];
    expect(0,56,Ended,12);
    replySDP(0);
    lastRefresh=nil;
    connectPhone(57);
    lastRefresh=[NSDate new];
    advance(250);
    assert(stage==5);
    replySDP(0);
    replyOpen();
    expect(0,57,Connected,512);
    disconnectPhone(57);
    lastRefresh=nil;
    puts("PASS  Native / new service update, recent paired record and unchanged unpaired cache");
}
static void lateChannelEvents(void) {
    connectPhone(90);
    replySDP(0);
    __weak id<IOBluetoothRFCOMMChannelDelegate> prior=channelDelegate;
    IOBluetoothRFCOMMChannel *old=channel;
    advance(10000);
    expect(0,90,Ended,13);
    connectPhone(91);
    replySDP(0);
    assert(prior && old!=channel);
    uint8_t bytes[4]={42,1,2,3};
    [prior rfcommChannelOpenComplete:old status:-1];
    [prior rfcommChannelData:old data:bytes length:sizeof(bytes)];
    [prior rfcommChannelClosed:old];
    drain();
    assert(count==0 && stage==5);
    replyOpen();
    expect(0,91,Connected,512);
    [channelDelegate rfcommChannelData:channel data:bytes length:sizeof(bytes)];
    memset(bytes,0,sizeof(bytes));
    drain();
    expect(1,91,4,0);
    assert(firstByte==42 && events[1].code==4 && count==2);
    disconnectPhone(91);
    puts("PASS  Native / channel timeout, late events and borrowed packet ownership across retries");
}
static void dataBeforeReady(void) {
    uint8_t a[]={11,12,13}, b[]={42,43};
    connectPhone(93);
    replySDP(0);
    [channelDelegate rfcommChannelData:channel data:a length:sizeof(a)];
    memset(a,0,sizeof(a));
    drain();
    maxPacket=0;
    replyOpen();
    [channelDelegate rfcommChannelData:channel data:b length:sizeof(b)];
    memset(b,0,sizeof(b));
    drain();
    assert(!count);
    maxPacket=512;
    advance(250);
    expect(0,93,Connected,512);
    assert(count==3 && events[1].code==3 && events[2].code==2 && firstByte==42);
    expect(1,93,4,0);
    expect(2,93,4,0);
    replyOpen();
    assert(count==3);
    disconnectPhone(93);
    puts("PASS  Native / buffered fragments before open and delayed MTU arrive once in order");

    for (int mismatch=0;mismatch<2;mismatch++) {
        connectPhone(94);
        replySDP(0);
        [channelDelegate rfcommChannelData:channel data:a length:sizeof(a)];
        drain();
        assert(!count);
        if (mismatch) {
            actualNumber=8;
            replyOpen();
            expect(0,94,Ended,5);
            assert(count==1);
            actualNumber=7;
        }
        disconnectPhone(94);
        connectPhone(95);
        replySDP(0);
        replyOpen();
        expect(0,95,Connected,512);
        assert(count==1);
        disconnectPhone(95);
    }
    puts("PASS  Native / cancel and channel mismatch discard pending data before retry");

    connectPhone(96);
    replySDP(0);
    for (int i=0;i<65;i++) {
        [channelDelegate rfcommChannelData:channel data:a length:sizeof(a)];
        drain();
    }
    expect(0,96,Ended,5);
    assert(count==1 && !channelDelegate);
    disconnectPhone(96);
    puts("PASS  Native / an overflowing pre-open buffer closes cleanly without publishing a partial stream");
}
static void lateServiceEvents(void) {
    servicePresent=NO;
    connectPhone(92);
    __weak id<IOBluetoothDeviceAsyncCallbacks> first=sdp;
    advance(8000);
    assert(first && first!=sdp && stage==4);
    [first sdpQueryComplete:phone status:-1];
    drain();
    assert(!count);
    servicePresent=YES;
    replySDP(0);
    replyOpen();
    expect(0,92,Connected,512);
    disconnectPhone(92);
    puts("PASS  Native / silent standard SDP, late error and successful targeted query");
}
static void lostDeviceReplies(void) {
    __weak id<IOBluetoothDeviceAsyncCallbacks> old[20]={nil};
    for (int i=0;i<20;i++) {
        servicePresent=NO;
        connectPhone(60+i);
        old[i]=sdp;
        servicePresent=YES;
        advance(250);
        replyOpen();
        expect(0,60+i,Connected,512);
        disconnectPhone(60+i);
    }
    assert(old[0] && !old[19]);
    for (int i=0;i<20;i++) [old[i] sdpQueryComplete:phone status:-1];
    drain();
    connectPhone(80);
    assert(sdp);
    replySDP(0);
    replyOpen();
    expect(0,80,Connected,512);
    disconnectPhone(80);
    puts("PASS  Native / bounded callback targets tolerate repeated missing SDP notifications");
}
static void stress(void) {
    unsigned before=created;
    for (int i=0;i<2000;++i) {
        @autoreleasepool {
            search(i+20);
            if (i%2) {
                cs_bt_stop(i+20);
                drain();
                assert(!count);
            } else {
                finish(0,NO);
                assert(count==1);
                expect(0,i+20,Done,0);
            }
            releaseSystemHold();
            advance(15000);
        }
    }
    assert(created==before+2000 && created==disposed && detaches==created);
    puts("PASS  Native / 2000 alternating completions and cancellations, all inquiries released");
}
static void exceptionalDetach(void) {
    search(15);
    failDetach=YES;
    finish(0,NO);
    failDetach=NO;
    expect(0,15,Done,0);
    heldBySystem=nil;
    assert(attachedAtDisposal==1 && staleAtDisposal==0 && created==disposed);
    puts("PASS  Native / receiver survives even if framework refuses to detach");
}
int main(void) {
    @autoreleasepool {
        phone=[IOBluetoothDevice new];
        completeNormally();
        abortAndFail();
        cancelAndRetry();
        pairedDevices();
        immediateConnection(YES);
        immediateConnection(NO);
        slowScanAndHandoff();
        stateBeforeCallbacks();
        perStepFailures();
        serviceRecovery();
        cachedRecords();
        lateChannelEvents();
        dataBeforeReady();
        lateServiceEvents();
        lostDeviceReplies();
        stress();
        exceptionalDetach();
        phone=nil;
    }
    assert(writeAt==readAt && created==disposed && !staleAtDisposal);
    printf("Native  %u inquiries disposed, %u stale delegates\n",disposed,staleAtDisposal);
    return 0;
}
#endif
