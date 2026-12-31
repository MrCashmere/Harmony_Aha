#include "CommShare.h"

// IOBluetooth delegates, inquiry, SDP and channel control all run on the AppKit
// run loop. The owner number disambiguates late callbacks after a cancellation.
typedef void (*CSReport)(int64_t owner,int kind,int status,const void *bytes,int length,const char *label);
enum { Device=1, InquiryDone=2, Connected=3, Payload=4, WriteDone=5, Ended=6 };
@class CSRadio;
static CSRadio *current;
// performSDPQuery:uuids: has no cancellation handle. Keep its target valid
// through a late completion even if the user already cancelled or retried.
static NSMutableSet *outstandingQueries;
@interface CSRadio : NSObject<IOBluetoothDeviceInquiryDelegate,IOBluetoothDeviceAsyncCallbacks,IOBluetoothRFCOMMChannelDelegate> {
    IOBluetoothDeviceInquiry *inquiry;
    IOBluetoothDevice *peer;
    IOBluetoothSDPUUID *service;
    IOBluetoothRFCOMMChannel *stream;
    NSData *transmitting;
    uintptr_t generation;
    BOOL opened;
}
@property(nonatomic) int64_t owner;
@property(nonatomic) CSReport report;
- (void)begin:(NSString *)address service:(NSData *)uuid;
- (void)stop:(int)reason;
- (void)send:(NSData *)packet;
@end

@implementation CSRadio
- (void)stop:(int)reason {
    if (self!=current) return;
    CSRadio *keepAlive __attribute__((objc_precise_lifetime))=self;
    current=nil;
    @try {
        if (inquiry) {
            [inquiry setDelegate:nil];
            [inquiry stop];
            inquiry=nil;
        }
        if (stream) {
            [stream setDelegate:nil];
            [stream closeChannel];
            stream=nil;
        }
        transmitting=nil;
        peer=nil;
    } @catch(id e) {}
    if (reason) keepAlive.report(keepAlive.owner,Ended,reason,NULL,0,NULL);
}
- (void)found:(IOBluetoothDevice *)d {
    if (self!=current || !d.addressString) return;
    _report(_owner,Device,[d isPaired],d.addressString.UTF8String,0,d.name.UTF8String);
}
- (void)begin:(NSString *)address service:(NSData *)uuid {
    @try {
        // CoreBluetooth power and authorization were checked on the main
        // queue. Modern Macs need not expose a legacy host controller.
        if (!address) {
            NSArray *list=[IOBluetoothDevice pairedDevices];
            for (NSUInteger i=0;i<list.count;i++) [self found:[list objectAtIndex:i]];
            inquiry=[IOBluetoothDeviceInquiry inquiryWithDelegate:self];
            [inquiry setInquiryLength:8];
            [inquiry setUpdateNewDeviceNames:YES];
            if (!inquiry || [inquiry start]!=0) [self stop:2];
            return;
        }
        peer=[IOBluetoothDevice deviceWithAddressString:address];
        service=[IOBluetoothSDPUUID uuidWithBytes:(void *)uuid.bytes length:(unsigned int)uuid.length];
        if (!peer || !service) { [self stop:3]; return; }
        if (!outstandingQueries) outstandingQueries=[NSMutableSet new];
        if (outstandingQueries.count>=8) { [self stop:9]; return; }
        [outstandingQueries addObject:self];
        if ([peer performSDPQuery:self uuids:@[service]]!=0) {
            [outstandingQueries removeObject:self];
            [self stop:3];
        }
    } @catch(id e) {
        [outstandingQueries removeObject:self];
        [self stop:8];
    }
}
- (void)deviceInquiryDeviceFound:(IOBluetoothDeviceInquiry *)sender device:(IOBluetoothDevice *)device {
    @try { if (sender==inquiry) [self found:device]; } @catch(id e) {}
}
- (void)deviceInquiryDeviceNameUpdated:(IOBluetoothDeviceInquiry *)sender device:(IOBluetoothDevice *)device devicesRemaining:(uint32_t)left {
    @try { if (sender==inquiry) [self found:device]; } @catch(id e) {}
}
- (void)deviceInquiryComplete:(IOBluetoothDeviceInquiry *)sender error:(IOReturn)error aborted:(BOOL)aborted {
    if (self!=current || sender!=inquiry) return;
    inquiry=nil;
    _report(_owner,InquiryDone,(error || aborted)?2:0,NULL,0,NULL);
    [self stop:0];
}
// IOBluetoothDeviceAsyncCallbacks requires all three notifications. A
// remote-name response never establishes an authenticated connection.
- (void)remoteNameRequestComplete:(IOBluetoothDevice *)device status:(IOReturn)status {
    if (self==current && inquiry && status==0) [self found:device];
}
- (void)connectionComplete:(IOBluetoothDevice *)device status:(IOReturn)status {
    if (self==current && device==peer && !opened && status!=0) [self stop:5];
}
- (void)sdpQueryComplete:(IOBluetoothDevice *)device status:(IOReturn)status {
    CSRadio *keepAlive __attribute__((objc_precise_lifetime))=self;
    [outstandingQueries removeObject:keepAlive];
    if (self!=current || device!=peer || stream) return;
    @try {
        if (status) { [self stop:3]; return; }
        IOBluetoothSDPServiceRecord *record=[device getServiceRecordForUUID:service];
        BluetoothRFCOMMChannelID channel=0;
        if (!record || [record getRFCOMMChannelID:&channel]!=0 || !channel || channel>30) { [self stop:4]; return; }
        IOBluetoothRFCOMMChannel *pending=nil;
        IOReturn rc=[device openRFCOMMChannelAsync:&pending withChannelID:channel delegate:self];
        if (self!=current) return;
        if (rc!=0 || !pending) { [self stop:5]; return; }
        stream=pending;
    } @catch(id e) { [self stop:8]; }
}
- (void)rfcommChannelOpenComplete:(IOBluetoothRFCOMMChannel *)channel status:(IOReturn)status {
    if (self!=current || opened || (stream && stream!=channel)) return;
    @try {
        if (status || !channel || ![channel isOpen] || ![channel getMTU]) { [self stop:5]; return; }
        opened=YES;
        stream=channel;
        NSString *local=[[IOBluetoothHostController defaultController] addressAsString];
        _report(_owner,Connected,(int)[channel getMTU],NULL,0,local.UTF8String);
    } @catch(id e) { [self stop:8]; }
}
- (void)rfcommChannelData:(IOBluetoothRFCOMMChannel *)channel data:(void *)bytes length:(size_t)length {
    if (self!=current || channel!=stream || !bytes || !length) return;
    if (length>1048600) { [self stop:6]; return; }
    _report(_owner,Payload,0,bytes,(int)length,NULL);
}
- (void)rfcommChannelClosed:(IOBluetoothRFCOMMChannel *)channel {
    if (self==current && channel==stream) {
        stream=nil;
        [self stop:6];
    }
}
- (void)send:(NSData *)packet {
    if (self!=current) return;
    @try {
        if (!opened || transmitting || !packet.length || packet.length>[stream getMTU]) { [self stop:7]; return; }
        transmitting=packet;
        generation++;
        if ([stream writeAsync:(void *)packet.bytes length:(unsigned short)packet.length refcon:(void *)generation]!=0)
            [self stop:7];
    } @catch(id e) { [self stop:8]; }
}
- (void)rfcommChannelWriteComplete:(IOBluetoothRFCOMMChannel *)channel refcon:(void *)refcon status:(IOReturn)status {
    if (self!=current || channel!=stream || !transmitting || (uintptr_t)refcon!=generation) return;
    transmitting=nil;
    if (status) [self stop:7];
    else _report(_owner,WriteDone,0,NULL,0,NULL);
}
- (void)rfcommChannelWriteComplete:(IOBluetoothRFCOMMChannel *)channel refcon:(void *)refcon status:(IOReturn)status bytesWritten:(size_t)written {
    if (self!=current || channel!=stream || !transmitting || (uintptr_t)refcon!=generation) return;
    if (written!=transmitting.length) { [self stop:7]; return; }
    [self rfcommChannelWriteComplete:channel refcon:refcon status:status];
}
@end

CS_API void cs_bt_start(int64_t owner,const char *address,const uint8_t *service,CSReport report) {
    @autoreleasepool {
        NSString *label=address ? @(address) : nil;
        NSData *uuid=service ? [NSData dataWithBytes:service length:16] : nil;
        dispatch_async(dispatch_get_main_queue(),^{
            if (current) { report(owner,Ended,9,NULL,0,NULL); return; }
            current=[CSRadio new];
            current.report=report;
            current.owner=owner;
            [current begin:label service:uuid];
        });
    }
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
