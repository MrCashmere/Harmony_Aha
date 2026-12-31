#pragma once
#include <stdbool.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include <dispatch/dispatch.h>
#include <pthread.h>
#ifdef CS_CROSS
#include "DarwinABI.h"
#else
#import <Foundation/Foundation.h>
#import <IOBluetooth/IOBluetooth.h>
#import <CoreBluetooth/CoreBluetooth.h>
#import <CoreLocation/CoreLocation.h>
#import <CoreWLAN/CoreWLAN.h>
#import <Security/Security.h>
#import <ServiceManagement/ServiceManagement.h>
#endif
#define CS_API __attribute__((visibility("default")))
static inline void CSRadioAfter(unsigned milliseconds,dispatch_block_t task) {
    dispatch_after(dispatch_time(DISPATCH_TIME_NOW,(int64_t)milliseconds*NSEC_PER_MSEC),
                   dispatch_get_main_queue(),task);
}
static inline void CSMain(dispatch_block_t block) {
    if (pthread_main_np()) block();
    else dispatch_sync(dispatch_get_main_queue(), block);
}
static inline void CSString(char *buf, size_t cap, NSString *s) {
    const char *p = [s UTF8String];
    if (p && strlen(p) < cap) strlcpy(buf, p, cap);
    else buf[0] = 0;
}
static inline BOOL CSMacEqual(NSString *a,NSString *b) {
    return a && b && [a caseInsensitiveCompare:b] == 0;
}
