// The Linux runner only needs libobjc2 and these small Foundation stand-ins.
// Apple builds of the tests use the real Foundation classes instead.
#pragma once
#import <objc/runtime.h>
#include <stdint.h>
typedef unsigned long NSUInteger;
__attribute__((objc_root_class))
@interface NSObject {
    Class isa;
}
+ (instancetype)new;
- (void)dealloc;
@end
@interface NSString : NSObject
+ (instancetype)stringWithUTF8String:(const char *)s;
- (const char *)UTF8String;
@end
@interface NSDate : NSObject
- (BOOL)isEqualToDate:(NSDate *)other;
- (double)timeIntervalSinceNow;
@end
@interface NSData : NSObject
+ (instancetype)dataWithBytes:(const void *)bytes length:(NSUInteger)length;
- (const void *)bytes;
- (NSUInteger)length;
@end
@interface NSArray : NSObject
+ (instancetype)arrayWithObjects:(const id[])objects count:(NSUInteger)count;
- (NSUInteger)count;
- (id)objectAtIndex:(NSUInteger)index;
@end
@interface NSMutableSet : NSObject
- (void)addObject:(id)value;
- (void)removeObject:(id)value;
- (NSUInteger)count;
@end
