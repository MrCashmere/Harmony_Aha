#import "TestFoundation.h"
#include <assert.h>
#include <string.h>

@implementation NSDate
- (BOOL)isEqualToDate:(NSDate *)other { return self==other; }
- (double)timeIntervalSinceNow { return -5; }
@end

@implementation NSString { char text[96]; }
+ (instancetype)stringWithUTF8String:(const char *)s {
    NSString *value=[self new];
    assert(strlen(s)<sizeof(value->text));
    strcpy(value->text,s);
    return value;
}
- (const char *)UTF8String { return text; }
@end

@implementation NSData { uint8_t storage[64]; NSUInteger size; }
+ (instancetype)dataWithBytes:(const void *)bytes length:(NSUInteger)length {
    NSData *value=[self new];
    assert(length<=sizeof(value->storage));
    memcpy(value->storage,bytes,length);
    value->size=length;
    return value;
}
- (const void *)bytes { return storage; }
- (NSUInteger)length { return size; }
@end

@implementation NSArray { id item; }
+ (instancetype)arrayWithObjects:(const id[])objects count:(NSUInteger)count {
    NSArray *list=[self new];
    assert(count<=1);
    if (count) list->item=objects[0];
    return list;
}
- (NSUInteger)count { return item?1:0; }
- (id)objectAtIndex:(NSUInteger)index { assert(!index && item); return item; }
@end

@implementation NSMutableSet { id item; }
- (void)addObject:(id)value { assert(!item); item=value; }
- (void)removeObject:(id)value { if (value==item) item=nil; }
- (NSUInteger)count { return item?1:0; }
@end
