#!/system/bin/sh
[ "$BOOTMODE" = true ] || abort "请通过 Magisk 或 KernelSU 管理器安装"
[ "$API" -ge 29 ] || abort "需要 Android 10 或更高版本"
case "$ARCH" in
  arm64|x64|x86_64) ;;
  *) abort "配套 APK 只包含 arm64-v8a 和 x86_64" ;;
esac
[ -x /system/bin/ip ] || abort "缺少 /system/bin/ip"
set_perm "$MODPATH/lease.sh" 0 0 0700
set_perm "$MODPATH/action.sh" 0 0 0755
ui_print "无需挂载 system，无开机常驻进程"
ui_print "安装对应的接收端 APK 并重启后，在应用中主动连接"
ui_print "请勿同时启用其他 VPN"
