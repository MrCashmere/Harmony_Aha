// Test substitute for the platform imports in Native/CommShare.h. The runner
// compiles the production Bluetooth.m in isolation with only this include path.
#pragma once
#include <stdint.h>
#include <string.h>
#include <stdlib.h>
#ifdef __APPLE__
#import <Foundation/Foundation.h>
#else
#import "TestFoundation.h"
#endif
// Avoid class collisions if a host has already loaded the Apple framework.
#define IOBluetoothDevice CSFixtureDevice
#define IOBluetoothDeviceInquiry CSFixtureInquiry
#define IOBluetoothHostController CSFixtureController
#define IOBluetoothRFCOMMChannel CSFixtureChannel
#define IOBluetoothSDPServiceRecord CSFixtureService
#define IOBluetoothSDPUUID CSFixtureUUID
#import "../Native/BluetoothABI.h"
#define CS_API
typedef void (*CSCallback)(int64_t,int,int,const void *,int,const char *);
void cs_bt_start(int64_t owner,const char *address,const uint8_t *service,CSCallback report);
void cs_bt_stop(int64_t owner);
void cs_bt_paired(int64_t owner,CSCallback report);
void cs_bt_write(int64_t owner,const uint8_t *data,int length);

// A manually drained queue makes the order of cancellation and late events
// reproducible without timers. No system device, radio, or main loop needed.
typedef void (^CSTask)(void);
void CSRadioAfter(unsigned milliseconds,CSTask block);
void CSEnqueue(void *queue,CSTask block);
#undef dispatch_get_main_queue
#undef dispatch_async
#define dispatch_get_main_queue() NULL
#define dispatch_async CSEnqueue
