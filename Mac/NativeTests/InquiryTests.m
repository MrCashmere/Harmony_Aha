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
void CSEnqueue(void *queue,CSTask block) {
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

static IOBluetoothDeviceInquiry *heldBySystem;
static __weak id<IOBluetoothDeviceInquiryDelegate> receiver;
static unsigned created, disposed, attachedAtDisposal, staleAtDisposal, stops, detaches;
static BOOL failedStart, noInquiry, synchronousFinish, failDetach, includePaired;
static IOBluetoothDevice *phone;
static __weak id<IOBluetoothDeviceAsyncCallbacks> sdp;
static __weak id<IOBluetoothRFCOMMChannelDelegate> channelDelegate;
static IOBluetoothRFCOMMChannel *channel;
static unsigned channelCloses, channelDetaches;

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
- (IOReturn)start {
    assert(assigned && watched);
    if (synchronousFinish) [receiver deviceInquiryComplete:self error:0 aborted:NO];
    return failedStart?-1:0;
}
- (IOReturn)stop {
    assert(!stopped && (!assigned || failDetach));
    stopped=YES;
    stops++;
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
    assert(!strcmp(address.UTF8String,"02-11-22-33-44-55"));
    return phone;
}
- (NSString *)addressString { return [NSString stringWithUTF8String:"02-11-22-33-44-55"]; }
- (NSString *)name { return [NSString stringWithUTF8String:"Phone"]; }
- (BOOL)isPaired { return includePaired; }
- (IOReturn)performSDPQuery:(id)target uuids:(NSArray *)uuids {
    assert(uuids.count==1);
    sdp=target;
    return 0;
}
- (IOBluetoothSDPServiceRecord *)getServiceRecordForUUID:(IOBluetoothSDPUUID *)uuid {
    assert(uuid);
    return [IOBluetoothSDPServiceRecord new];
}
- (IOReturn)openRFCOMMChannelAsync:(IOBluetoothRFCOMMChannel **)outChannel withChannelID:(BluetoothRFCOMMChannelID)number delegate:(id)delegate {
    assert(number==7);
    channel=[IOBluetoothRFCOMMChannel new];
    *outChannel=channel;
    [channel setDelegate:delegate];
    return 0;
}
@end
@implementation IOBluetoothSDPUUID
+ (instancetype)uuidWithBytes:(void *)bytes length:(unsigned int)length {
    assert(bytes && length==16);
    return [self new];
}
@end
@implementation IOBluetoothSDPServiceRecord
- (IOReturn)getRFCOMMChannelID:(BluetoothRFCOMMChannelID *)value { *value=7; return 0; }
@end
@implementation IOBluetoothHostController
+ (instancetype)defaultController { return nil; }
- (NSString *)addressAsString { return nil; }
- (unsigned int)powerState { return 1; }
@end
@implementation IOBluetoothRFCOMMChannel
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
- (unsigned short)getMTU { return 512; }
- (BOOL)isOpen { return YES; }
@end

#ifdef CS_MANAGED_TEST
// Loaded only by the separate .NET integration test process. The test drives
// the framework callbacks while C# calls the same exports as the Mac app.
int cs_permission(int kind,int request) { assert(kind==1); return 1; }
enum { Pump, ListPaired, CompleteScan, FreeInquiry, Connect, VerifyClosed };
unsigned cs_fixture_step(int command) {
    @autoreleasepool {
        if (!phone) phone=[IOBluetoothDevice new];
        includePaired=command==ListPaired;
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
        } else if (command==Connect) {
            assert(sdp);
            [sdp sdpQueryComplete:phone status:0];
            [channelDelegate rfcommChannelOpenComplete:channel status:0];
        } else if (command==VerifyClosed) {
            assert(channel && !channelDelegate && channelCloses==1 && channelDetaches==1);
            channel=nil;
            phone=nil;
        }
        drain();
    }
    if (command==FreeInquiry) assert(created==disposed && created==detaches && !attachedAtDisposal);
    return created;
}
#else
enum { Found=1, Done=2, Connected=3, WriteDone=5, Ended=6 };
typedef struct { int64_t owner; int kind,status; } Event;
static Event events[16];
static int count;
static void observe(int64_t owner,int kind,int status,const void *bytes,int length,const char *label) {
    assert(count<16);
    if (kind==Found) {
        assert(bytes && !strcmp(bytes,"02-11-22-33-44-55"));
        assert(label && !strcmp(label,"Phone"));
    }
    events[count++]=(Event){owner,kind,status};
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
    cs_bt_start(14,"02-11-22-33-44-55",uuid,observe);
    drain();
    assert(sdp);
    [receiver deviceInquiryComplete:heldBySystem error:0 aborted:YES];
    releaseSystemHold();
    assert(count==1);
    [sdp sdpQueryComplete:phone status:0];
    [channelDelegate rfcommChannelOpenComplete:channel status:0];
    expect(1,14,Connected,512);
    cs_bt_write(14,uuid,4);
    drain();
    expect(2,14,WriteDone,0);
    unsigned closed=channelCloses, detached=channelDetaches;
    if (remoteClose) {
        [channelDelegate rfcommChannelClosed:channel];
        expect(3,14,Ended,6);
    }
    cs_bt_stop(14);
    drain();
    assert(!channelDelegate && channelDetaches==detached+1);
    assert(channelCloses==closed+(remoteClose?0:1));
    channel=nil;
    puts(remoteClose?"PASS  Native / immediate pairing and remote close":"PASS  Native / immediate pairing and local close");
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
        stress();
        exceptionalDetach();
        phone=nil;
    }
    assert(writeAt==readAt && created==disposed && !staleAtDisposal);
    printf("Native  %u inquiries disposed, %u stale delegates\n",disposed,staleAtDisposal);
    return 0;
}
#endif
