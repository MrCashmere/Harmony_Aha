// Minimal root class for libobjc2. Compile this file alone without ARC.
#import "TestFoundation.h"
#import <objc/objc-arc.h>

@implementation NSObject
+ (instancetype)new { return class_createInstance(self,0); }
- (void)dealloc { object_dispose(self); }
- (id)retain { return objc_retain(self); }
- (id)autorelease { return objc_autorelease(self); }
- (void)release { objc_release(self); }
- (void)_ARCCompliantRetainRelease {}
@end
