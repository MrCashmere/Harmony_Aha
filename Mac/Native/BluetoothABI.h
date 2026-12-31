// Shared declarations for the Darwin cross-build and radio test doubles.
// Native macOS builds of the application always use the Apple SDK.
#pragma once
typedef int IOReturn;
typedef unsigned char BluetoothRFCOMMChannelID;
@class NSDate;
@class IOBluetoothDevice, IOBluetoothDeviceInquiry, IOBluetoothRFCOMMChannel;
@protocol IOBluetoothDeviceAsyncCallbacks
- (void)remoteNameRequestComplete:(IOBluetoothDevice *)device status:(IOReturn)status;
- (void)connectionComplete:(IOBluetoothDevice *)device status:(IOReturn)status;
- (void)sdpQueryComplete:(IOBluetoothDevice *)device status:(IOReturn)status;
@end
@protocol IOBluetoothDeviceInquiryDelegate
@optional
- (void)deviceInquiryDeviceFound:(IOBluetoothDeviceInquiry *)sender device:(IOBluetoothDevice *)device;
- (void)deviceInquiryDeviceNameUpdated:(IOBluetoothDeviceInquiry *)sender device:(IOBluetoothDevice *)device devicesRemaining:(uint32_t)left;
- (void)deviceInquiryComplete:(IOBluetoothDeviceInquiry *)sender error:(IOReturn)error aborted:(BOOL)aborted;
@end
@protocol IOBluetoothRFCOMMChannelDelegate
@optional
- (void)rfcommChannelData:(IOBluetoothRFCOMMChannel *)channel data:(void *)bytes length:(size_t)length;
- (void)rfcommChannelOpenComplete:(IOBluetoothRFCOMMChannel *)channel status:(IOReturn)status;
- (void)rfcommChannelClosed:(IOBluetoothRFCOMMChannel *)channel;
- (void)rfcommChannelWriteComplete:(IOBluetoothRFCOMMChannel *)channel refcon:(void *)refcon status:(IOReturn)status;
- (void)rfcommChannelWriteComplete:(IOBluetoothRFCOMMChannel *)channel refcon:(void *)refcon status:(IOReturn)status bytesWritten:(size_t)written;
@end
@interface IOBluetoothHostController : NSObject
+ (instancetype)defaultController;
- (NSString *)addressAsString;
- (unsigned int)powerState;
@end
@interface IOBluetoothSDPUUID : NSData
+ (instancetype)uuidWithBytes:(void *)bytes length:(unsigned int)length;
@end
@interface IOBluetoothSDPServiceRecord : NSObject
- (IOReturn)getRFCOMMChannelID:(BluetoothRFCOMMChannelID *)channel;
@end
@interface IOBluetoothRFCOMMChannel : NSObject
- (IOReturn)closeChannel;
- (IOReturn)setDelegate:(id)delegate;
- (id)delegate;
- (IOBluetoothDevice *)getDevice;
- (BluetoothRFCOMMChannelID)getChannelID;
- (IOReturn)writeAsync:(void *)data length:(unsigned short)length refcon:(void *)refcon;
- (unsigned short)getMTU;
- (BOOL)isOpen;
@end
@interface IOBluetoothDevice : NSObject
+ (instancetype)deviceWithAddressString:(NSString *)address;
+ (NSArray *)pairedDevices;
- (NSString *)addressString;
- (NSString *)name;
- (BOOL)isPaired;
- (BOOL)isConnected;
- (IOReturn)openConnection:(id)target;
- (IOReturn)performSDPQuery:(id)target;
- (IOReturn)performSDPQuery:(id)target uuids:(NSArray *)uuids;
- (NSDate *)getLastServicesUpdate;
- (IOBluetoothSDPServiceRecord *)getServiceRecordForUUID:(IOBluetoothSDPUUID *)uuid;
- (IOReturn)openRFCOMMChannelAsync:(IOBluetoothRFCOMMChannel **)channel withChannelID:(BluetoothRFCOMMChannelID)channelID delegate:(id)delegate;
@end
@interface IOBluetoothDeviceInquiry : NSObject
+ (instancetype)inquiryWithDelegate:(id)delegate;
- (void)setInquiryLength:(unsigned char)length;
- (void)setUpdateNewDeviceNames:(BOOL)value;
- (NSArray *)foundDevices;
- (void)setDelegate:(id)delegate;
- (IOReturn)start;
- (IOReturn)stop;
@end
