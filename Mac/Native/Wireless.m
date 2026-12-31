#include "CommShare.h"
#include <ifaddrs.h>
#include <net/if.h>
#include <net/if_dl.h>
#include <stdio.h>

@interface CSPermission : NSObject<CBCentralManagerDelegate>
@end
@implementation CSPermission
- (void)centralManagerDidUpdateState:(CBCentralManager *)manager { (void)manager; }
@end
static CSPermission *permission;
static CBCentralManager *central;
static CLLocationManager *location;

// 0 pending, 1 authorized, 2 denied, 3 radio off, 4 unavailable.
CS_API int cs_permission(int kind, int request) {
    __block int result=4;
    CSMain(^{
        @autoreleasepool { @try {
            if (kind==1) {
                NSInteger status=[CBManager authorization];
                if (request && !central && (status==0 || status==3)) {
                    permission=[CSPermission new];
                    central=[[CBCentralManager alloc] initWithDelegate:permission queue:nil];
                }
                if (status==0) result=0;
                else if (status!=3) result=2;
                else if (central && central.state==4) result=3;
                else if (central && central.state==2) result=4;
                else if (central && central.state==3) result=2;
                else if (central && central.state<=1) result=0;
                else result=1;
            } else if (kind==2) {
                if (!location) location=[CLLocationManager new];
                int status=location.authorizationStatus;
                if (status==0 && request) [location requestWhenInUseAuthorization];
                result=status==0?0:(status==3 || status==4)?1:2;
            }
        } @catch(id e) { result=4; } }
    });
    return result;
}

static int CSFrequency(CWChannel *channel) {
    int n=(int)channel.channelNumber;
    if (channel.channelBand==kCWChannelBand2GHz && n>=1 && n<=14)
        return n==14 ? 2484 : 2407+n*5;
    if (channel.channelBand==kCWChannelBand5GHz && n>=32 && n<=177) return 5000+n*5;
    if (channel.channelBand==kCWChannelBand6GHz && n>=1 && n<=233) return n==2?5935:5950+n*5;
    return 0;
}
typedef struct {
    int powered, associated, frequency, index;
    char name[32], mac[18], bssid[18], ssid[33];
} CSWifiInfo;
static void CSLinkAddress(CSWifiInfo *info, CWInterface *iface) {
    CSString(info->mac,sizeof(info->mac),iface.hardwareAddress);
    struct ifaddrs *list=NULL;
    if (getifaddrs(&list)) return;
    for (struct ifaddrs *it=list;it;it=it->ifa_next) {
        if (!it->ifa_addr || it->ifa_addr->sa_family!=AF_LINK || strcmp(it->ifa_name,info->name)) continue;
        struct sockaddr_dl *dl=(struct sockaddr_dl *)it->ifa_addr;
        if (dl->sdl_alen!=6) continue;
        const unsigned char *m=(const unsigned char *)LLADDR(dl);
        if ((m[0]&1) || ((m[0]==2 || m[0]==0) && !(m[1]|m[2]|m[3]|m[4]|m[5]))) continue;
        snprintf(info->mac,sizeof(info->mac),"%02x:%02x:%02x:%02x:%02x:%02x",m[0],m[1],m[2],m[3],m[4],m[5]);
        break;
    }
    freeifaddrs(list);
}
CS_API int cs_wifi_info(CSWifiInfo *info) {
    @autoreleasepool { @try {
        if (!info) return -1;
        memset(info,0,sizeof(*info));
        CWInterface *iface=[[CWWiFiClient sharedWiFiClient] interface];
        if (!iface) return -2;
        CSString(info->name,sizeof(info->name),iface.interfaceName);
        info->index=(int)if_nametoindex(info->name);
        info->powered=iface.powerOn;
        info->frequency=CSFrequency(iface.wlanChannel);
        CSString(info->bssid,sizeof(info->bssid),iface.bssid);
        CSString(info->ssid,sizeof(info->ssid),iface.ssid);
        info->associated=info->ssid[0] || info->bssid[0] || iface.ssidData.length ||
            (info->frequency && iface.interfaceMode==kCWInterfaceModeStation);
        CSLinkAddress(info,iface);
        return info->index>0 ? 0 : -2;
    } @catch(id e) {return -1;} }
}
static BOOL CSCurrent(CWInterface *iface, NSString *ssid, NSString *bssid) {
    if (!ssid || !bssid) return NO;
    if (!ssid.UTF8String[0] && !bssid.UTF8String[0])
        return !iface.ssidData.length && !iface.bssid && !iface.ssid &&
            !(iface.interfaceMode==kCWInterfaceModeStation && CSFrequency(iface.wlanChannel));
    return [ssid isEqualToString:iface.ssid] && CSMacEqual(bssid,iface.bssid);
}
// Called only on a worker. Check the expected source association immediately
// before switching too, because a scan can take several seconds.
CS_API int cs_wifi_join(const char *name,const char *previous,const char *oldBssid,
    const char *ssid,const char *bssid,int frequency,const char *password,const int *cancelled) {
    @autoreleasepool { @try {
        CWInterface *iface=[[CWWiFiClient sharedWiFiClient] interface];
        if (!iface || ![iface.interfaceName isEqualToString:@(name)] || !iface.powerOn) return 1;
        NSString *target=@(ssid), *base=@(bssid);
        NSError *err=nil;
        NSArray *networks=[[iface scanForNetworksWithName:target includeHidden:YES error:&err] allObjects];
        if (!networks || err) return 2;
        for (NSUInteger i=0;i<networks.count;i++) {
            CWNetwork *network=[networks objectAtIndex:i];
            if (![target isEqualToString:network.ssid] || !CSMacEqual(base,network.bssid)) continue;
            if (CSFrequency(network.wlanChannel)!=frequency || ![network supportsSecurity:kCWSecurityWPA2Personal] ||
                [network supportsSecurity:kCWSecurityNone]) return 4;
            if (!CSCurrent(iface,@(previous),@(oldBssid))) return 5;
            if (__atomic_load_n(cancelled,__ATOMIC_ACQUIRE)) return 6;
            return [iface associateToNetwork:network password:@(password) error:&err] ? 0 : 7;
        }
        return 3;
    } @catch(id e) {return -1;} }
}
CS_API int cs_wifi_leave(const char *name,const char *ssid,const char *bssid) {
    @autoreleasepool { @try {
        CWInterface *iface=[[CWWiFiClient sharedWiFiClient] interface];
        if (!iface || ![iface.interfaceName isEqualToString:@(name)]) return 1;
        if (!CSCurrent(iface,@(ssid),@(bssid))) return 5;
        [iface disassociate];
        return 0;
    } @catch(id e) { return -1; } }
}

// Verify ABI layout before the app requests any permission or opens a radio.
CS_API int cs_bridge_size(void) { return (int)sizeof(CSWifiInfo); }
CS_API int cs_login(int enabled) {
    @autoreleasepool { @try {
        SMAppService *service=[SMAppService mainAppService];
        if (!service) return 3;
        NSError *error=nil;
        if (enabled==1 && service.status!=1 && ![service registerAndReturnError:&error])
            return service.status==2 ? 2 : -1;
        if (enabled==0 && service.status!=0 && ![service unregisterAndReturnError:&error]) return -1;
        return (int)service.status;
    } @catch(id e) { return -1; } }
}
