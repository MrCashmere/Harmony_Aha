// Minimal public Objective-C declarations for the Linux/arm64 cross-build only.
// On macOS we import the installed Apple headers directly. Never include both.
#pragma once
#include <objc/NSObject.h>
#include <dispatch/dispatch.h>
typedef int OSStatus;
typedef const void * CFTypeRef;
typedef const void * CFDictionaryRef;
typedef const void * CFStringRef;
typedef NSInteger CWSecurity;
enum { kCWSecurityWPA2Personal=4, kCWSecurityNone=0, kCWInterfaceModeStation=1,
       kCWChannelBand2GHz=1, kCWChannelBand5GHz=2, kCWChannelBand6GHz=3,
       kBluetoothHCIPowerStateON=1, errSecItemNotFound=-25300, errSecDuplicateItem=-25299 };
@class NSError, NSDictionary, NSString, NSArray, CBManager;
@interface NSDate : NSObject
- (BOOL)isEqualToDate:(NSDate *)other;
- (double)timeIntervalSinceNow;
@end
@interface NSString : NSObject
+ (instancetype)stringWithUTF8String:(const char *)s;
- (const char *)UTF8String;
- (NSInteger)caseInsensitiveCompare:(NSString *)s;
- (BOOL)isEqualToString:(NSString *)s;
@end
@interface NSData : NSObject
+ (instancetype)dataWithBytes:(const void *)bytes length:(NSUInteger)len;
- (const void *)bytes;
- (NSUInteger)length;
@end
@interface NSMutableData : NSData
+ (instancetype)dataWithLength:(NSUInteger)len;
- (void *)mutableBytes;
@end
@interface NSArray : NSObject
+ (instancetype)arrayWithObjects:(const id[])objects count:(NSUInteger)count;
- (NSUInteger)count;
- (id)objectAtIndex:(NSUInteger)i;
@end
@interface NSSet : NSObject
- (NSArray *)allObjects;
- (NSUInteger)count;
@end
@interface NSMutableSet : NSSet
- (void)addObject:(id)object;
- (void)removeObject:(id)object;
@end
@interface NSDictionary : NSObject
+ (instancetype)dictionaryWithObjects:(const id[])objects forKeys:(const id[])keys count:(NSUInteger)count;
@end
@interface NSMutableDictionary : NSDictionary
- (void)setObject:(id)o forKeyedSubscript:(id)key;
@end
@interface NSNumber : NSObject
+ (NSNumber *)numberWithBool:(BOOL)value;
@end
@interface NSError : NSObject
- (NSInteger)code;
@end
@interface CLLocationManager : NSObject
- (int)authorizationStatus;
- (void)requestWhenInUseAuthorization;
+ (BOOL)locationServicesEnabled;
@end
@class CBCentralManager;
@protocol CBCentralManagerDelegate
- (void)centralManagerDidUpdateState:(CBCentralManager *)manager;
@end
@interface CBManager : NSObject
+ (NSInteger)authorization;
- (NSInteger)state;
@end
@interface CBCentralManager : CBManager
- (instancetype)initWithDelegate:(id)delegate queue:(dispatch_queue_t)queue;
@end
@interface CWChannel : NSObject
- (NSInteger)channelBand;
- (NSInteger)channelNumber;
@end
@interface CWNetwork : NSObject
- (NSString *)ssid;
- (NSString *)bssid;
- (CWChannel *)wlanChannel;
- (BOOL)supportsSecurity:(CWSecurity)security;
@end
@interface CWInterface : NSObject
- (NSString *)interfaceName;
- (NSString *)hardwareAddress;
- (NSString *)ssid;
- (NSData *)ssidData;
- (NSString *)bssid;
- (CWChannel *)wlanChannel;
- (BOOL)powerOn;
- (NSInteger)interfaceMode;
- (NSSet *)scanForNetworksWithName:(NSString *)name includeHidden:(BOOL)hidden error:(NSError **)error;
- (BOOL)associateToNetwork:(CWNetwork *)network password:(NSString *)password error:(NSError **)error;
- (void)disassociate;
@end
@interface CWWiFiClient : NSObject
+ (instancetype)sharedWiFiClient;
- (CWInterface *)interface;
@end
#include "BluetoothABI.h"
extern const CFStringRef kSecClass, kSecClassGenericPassword, kSecAttrService, kSecAttrAccount,
    kSecReturnData, kSecValueData, kSecAttrLabel;
extern OSStatus SecItemCopyMatching(CFDictionaryRef query,CFTypeRef *result);
extern OSStatus SecItemAdd(CFDictionaryRef attributes,CFTypeRef *result);
extern OSStatus SecItemUpdate(CFDictionaryRef query,CFDictionaryRef attributes);
extern OSStatus SecItemDelete(CFDictionaryRef query);
@interface SMAppService : NSObject
+ (instancetype)mainAppService;
- (NSInteger)status;
- (BOOL)registerAndReturnError:(NSError **)error;
- (BOOL)unregisterAndReturnError:(NSError **)error;
@end
