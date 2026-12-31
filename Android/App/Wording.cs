namespace CommShare.Receiver;

internal static class Wording
{
    public static string Label(string stage) => stage switch
    {
        "idle" => "尚未连接",
        "starting" => "正在准备",
        "offline-crypto" => "正在检查协议库",
        "offline-keystore" => "正在检查密钥存储",
        "offline-native" => "正在检查转发库",
        "offline-ok" => "离线自检通过",
        "root" => "正在检查模块授权",
        "group" => "正在创建 Wi-Fi 直连组",
        "link-check" => "正在核对直连接口",
        "inspected" => "本机检查通过",
        "bluetooth" => "正在连接手机蓝牙",
        "softbus" => "正在建立配对通道",
        "confirm" => "请在华为手机上确认",
        "pin" => "请输入六位授权码",
        "pairing" => "正在验证配对",
        "paired" => "本机已保存配对",
        "br-auth" => "正在验证手机身份",
        "peer-query" => "正在查询手机直连状态",
        "join" => "等待手机加入直连组",
        "p2p-auth" => "正在验证直连通道",
        "modem" => "正在协商通信共享",
        "data-call" => "正在等待移动数据配置",
        "phone-route" => "正在申请手机路由",
        "route" => "正在设置接收端路由",
        "check" => "正在验证 DNS 和 TLS",
        "verified" => "手机上网通路已验证",
        "vpn" => "正在启动本地 VPN",
        "online" => "正在使用手机流量",
        "stopping" => "正在断开并清理",
        "stopped" => "已停止",
        _ => "连接未完成"
    };

    public static string Hint(Snapshot s)
    {
        if (s.Error) return Explanation(s.Stage) + (s.Code is { } n ? $"（返回值 {n}）" : "");
        return s.Stage switch
        {
            "idle" => "在华为手机上打开通信共享、移动数据、蓝牙和 Wi-Fi，首次连接时停留在蓝牙设置页。",
            "offline-ok" => "协议加密、密钥存储和转发库已通过本机测试。尚未测试模块、无线连接或上网。",
            "offline-crypto" or "offline-keystore" or "offline-native" => "正在测试应用运行环境，不使用 root 或网络。",
            "inspected" => "模块、直连组和本机路由检查通过。已释放测试组，尚未连接手机。",
            "paired" => "请选择“验证通路”，让手机再次验证身份并测试移动数据。",
            "verified" => "已通过手机完成域名解析和 TLS 握手。测试连接已关闭，可以开始共享。",
            "confirm" or "softbus" or "bluetooth" => "请解锁手机并保持蓝牙设置页打开，留意两端的配对提示。",
            "pin" => "输入手机本次显示的六位数字。授权码不会保存。",
            "root" => "确认是本应用发起后，再在 Magisk 或 KernelSU 中授予超级用户权限。",
            "online" => $"已发送 {Size(s.Sent)}　已接收 {Size(s.Received)}\n统计来自本地 VPN，运营商计费可能不同。",
            "stopped" => "已结束本次操作。手机和接收端的配对会保留。",
            "stopping" => "正在释放本次连接使用的网络资源。",
            _ => "请保持两端的蓝牙和 Wi-Fi 开启。可随时停止。"
        };
    }

    private static string Size(ulong n) => n switch
    {
        < 1024 => $"{n} B", < 1048576 => $"{n / 1024d:F1} KB",
        < 1073741824 => $"{n / 1048576d:F1} MB", _ => $"{n / 1073741824d:F2} GB"
    };

    private static string Explanation(string code) => code switch
    {
        "offline-crypto" => "协议库或 AES-GCM 不可用，请核对安装包和 Android 版本。",
        "offline-keystore" => "Android 安全密钥存储不可用，请解锁设备后重试。",
        "offline-native" => "转发库、套接字或指定出口接口的功能不可用，请检查系统版本和 CPU 架构。",
        "bt-missing" or "bt-off" => "请确认本机支持经典蓝牙，并开启蓝牙。",
        "bt-address" => "请选择手机，或检查蓝牙地址格式。",
        "permission" => "请在系统设置中为接收端授予附近设备权限。旧版 Android 还需要定位权限。",
        "service" => "无法启动前台服务。请回到应用检查权限后重试。",
        "wifi-off" => "请开启本机 Wi-Fi，保持无线电可用。",
        "wfd-missing" => "系统没有提供可用的 Wi-Fi 直连接口。",
        "wfd-busy" => "本机直连服务正忙。请先结束投屏或快传。如无活动直连组，可手动重开 Wi-Fi 后重试。",
        "peer-busy" => "手机可能已有直连组。请结束投屏或快传后重试。",
        "wfd-create" or "group-config" => "无法建立可用的直连组。请检查定位开关、频段和设备的 Wi-Fi 直连支持。",
        "group-lost" or "module-link-lost" => "直连接口、组成员或信道发生变化，连接已停止。",
        "module" => "未能启动模块。请确认已安装对应 ZIP、重启设备，并允许本应用使用 root。",
        "module-conflict" or "module-busy" => "路由表、规则优先级或模块已被占用。未覆盖现有配置。",
        "module-neighbor" or "peer-address" or "peer-changed" => "未能核对手机的直连地址。请重新连接。",
        "module-uid-rule" => "系统的 ip 命令或内核不支持按 UID 路由，或没有权限。未切换全局路由。",
        "module-policy" or "module-route-lost" => "系统未按预期选择手机作为网关，或路由已变化。共享已停止。",
        "module-disabled" => "配套模块已停用或正在卸载，请在管理器中检查。",
        "module-flock" => "系统缺少 flock，无法保证会话互斥。",
        "group-cleanup" or "module-cleanup" => "未能确认资源释放。请检查 Wi-Fi 直连和模块状态，必要时重启。",
        "tun-cleanup" => "未能确认本地 VPN 已关闭，请在系统设置中检查连接或停止应用。",
        "rfcomm" => "未能打开手机的蓝牙服务。请检查系统蓝牙配对、手机可见性及通信共享开关。",
        "keystore" => "无法读取本机安全存储。请解除旧配对后重新配对。",
        "br-auth" or "p2p-proof" => "身份验证未通过。请检查两端是否还保留配对，必要时在两端解除后重新配对。",
        "br-dropped" or "phone-ended" or "link-ended" => "手机或蓝牙通道已断开。请检查距离和共享开关。",
        "timeout" or "link-timeout" or "join-timeout" or "ReceiveDeadline" => "等待响应超时。请保持手机解锁，检查蓝牙和 Wi-Fi 后重试。",
        "join-refused" => "手机未能加入直连组。可换用另一个频段后重试。",
        "p2p-auth" or "direct-session" or "direct-rejected" => "直连认证或业务通道未建立。请核对手机系统版本和配对状态。",
        "mobile-rejected" or "mobile-timeout" or "modem-ended" or "data-call" => "未能启用手机移动数据。请确认手机本身可上网，且通信共享已开启。",
        "phone-route" => "手机未接受此直连地址的共享路由。",
        "invalid-dns" or "dns" => "手机没有提供可用的 IPv4 DNS，或解析未能通过手机完成。",
        "tcp" or "tls" => "经手机访问验证站点失败。请检查移动网络、日期时间和站点可达性。",
        "vpn" or "tun" or "forwarder" => "本地 VPN 未能稳定运行。请停止其他 VPN 并检查系统授权。",
        "PhoneConfirmationRejectedOrMismatched" => "手机未批准本次配对，或确认与当前请求不一致。",
        "ProtocolOrCryptographicValidationFailed" or "PhoneAuthenticationError" => "配对验证未通过。请使用本次授权码，并核对手机端的配对记录。",
        _ when code.StartsWith("module-", StringComparison.Ordinal) => "模块未能核实接口或设置路由，请检查模块版本和 root 授权。",
        _ => "请检查设备权限、系统版本和手机端提示。下方阶段码可用于定位问题。"
    };
}
