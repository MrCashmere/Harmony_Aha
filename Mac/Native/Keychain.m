#include "CommShare.h"

// The login keychain is local to the logged in user. No shared access group,
// file-based export, iCloud synchronization or external password utility.
static NSMutableDictionary *CSQuery(int slot) {
    if (slot < 0 || slot > 1) return nil;
    NSString *account = slot ? @"station-recovery-v1" : @"paired-device-v1";
    return [@{
        (__bridge id)kSecClass: (__bridge id)kSecClassGenericPassword,
        (__bridge id)kSecAttrService: @"org.commshare.mac.local",
        (__bridge id)kSecAttrAccount: account
    } mutableCopy];
}
CS_API int cs_secret_read(int slot, uint8_t *out, int capacity, int *length) {
    @autoreleasepool { @try {
        NSMutableDictionary *query=CSQuery(slot);
        if (!query || !out || !length || capacity<=0) return -50;
        *length=0;
        query[(__bridge id)kSecReturnData]=@YES;
        CFTypeRef item=NULL;
        OSStatus code=SecItemCopyMatching((__bridge CFDictionaryRef)query,&item);
        NSData *data=(__bridge_transfer NSData *)item;
        if (code) return code;
        if (![data isKindOfClass:[NSData class]] || !data.length || data.length>(NSUInteger)capacity) return -50;
        memcpy(out,data.bytes,data.length);
        *length=(int)data.length;
        return 0;
    } @catch(id e) { return -1; } }
}
CS_API int cs_secret_save(int slot,const uint8_t *bytes,int length) {
    @autoreleasepool { @try {
        NSMutableDictionary *query=CSQuery(slot);
        if (!query || !bytes || length<1 || length>16384) return -50;
        NSMutableData *data=[NSMutableData dataWithLength:(NSUInteger)length];
        memcpy(data.mutableBytes,bytes,(size_t)length);
        @try {
            NSDictionary *values=@{(__bridge id)kSecValueData:data};
            OSStatus rc=SecItemUpdate((__bridge CFDictionaryRef)query,(__bridge CFDictionaryRef)values);
            if (rc==errSecItemNotFound) {
                query[(__bridge id)kSecAttrLabel]=slot?@"CommShare Wi-Fi Recovery":@"CommShare Pairing";
                query[(__bridge id)kSecValueData]=data;
                rc=SecItemAdd((__bridge CFDictionaryRef)query,NULL);
            }
            return rc;
        } @finally {
            memset_s(data.mutableBytes,data.length,0,data.length);
        }
    } @catch(id e) {return -1;} }
}
CS_API int cs_secret_delete(int slot) {
    @autoreleasepool { @try {
        NSMutableDictionary *query=CSQuery(slot);
        if (!query) return -50;
        OSStatus code=SecItemDelete((__bridge CFDictionaryRef)query);
        return code==errSecItemNotFound ? 0 : code;
    } @catch(id e){return -1;} }
}
