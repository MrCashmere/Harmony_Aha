# 把 CommShare 的接收端搬到 Android

研究基线为 [flypigJ/commshare × 4906834](https://github.com/flypigJ/commshare/tree/4906834406aadac195937849d564a86b079ae90c)，对应 2026-12-31 的提交。本文只讨论 Android 手机或平板接收另一台华为手机的移动数据。若要让安卓机提供华为式共享，需实现提供方的服务、蜂窝网络管理与路由授权，超出该仓库提供的接收端实现。

## 结论与选型

本目录保留 Android 接收端做 Wi-Fi Direct 组主（GO）的实验路径。仓库中的 [Mac 版](../../Mac/VALIDATION.md) 已实现手机发起建组协商的路径。两端的授权时序和网络角色有差异，Mac 的验证结果不能作为 Android 的兼容性结论。若真机停在邀请或入组阶段，先核对双方角色和事件顺序。

可以把接收端做成 **APK + Magisk / KernelSU 辅助模块**。上游的 C# 代码已具备独立配对、跨链路认证、业务协商及手机路由请求，复用这些状态机能减少对私有协议行为的猜测。平台移植的核心工作是让 Android 建立可控的 Wi-Fi Direct 组，并把其他应用的联网请求可靠地送到已认证的手机。

| 方案 | 收益 | 代价和判断 |
| --- | --- | --- |
| APK + 会话期 root 脚本 | Android 管权限与无线设备，模块只给接收器专用出口添加路由。可由同一用户交互停止 | 本原型采用。共享占用一个 VPN 槽，接收器需获 root |
| 纯 APK | 部署最简单，蓝牙、直连建组和 VPN 都有公开 API | 值得先在能暴露 Wi-Fi Direct `Network` 的 ROM 上试验。需要证明能读取真实组接口 MAC、将出站套接字绑定到该链路、让手机成为外网下一跳。仅有 `VpnService.protect()` 不能指定网关 |
| 仅 root 模块 | 可把协议放入用户态守护进程，并尝试系统级选路 | 蓝牙服务权限、Wi-Fi P2P 异步回调、PIN 确认、凭据保管、前台生命周期仍需实现。直接依赖私有 Binder 或修改系统路由对 ROM 和系统更新敏感 |
| 内核驱动或系统注入 | 可能更接近系统网络栈 | 当前没有证据表明协议需要内核代码。先确认真机互通，再评估性能、功耗及 VPN 共存的收益 |

**可靠性边界**　这是按固定版本源码实现的互操作实验。上游只声明 Windows 接收端。Android 的蓝牙可见性、GO 建组行为、手机是否认可接收器、手机侧回程、其他应用真实上网和管理器安装均需真机验收。不能根据 APK 能安装、手机已配对或收到一个业务回复就宣称共享可用。

## 控制面如何建立

1. **首次绑定。** 华为手机开启通信共享，用户在手机上确认，把手机上显示的六位授权码输入接收端。系统经典蓝牙配对与 CommShare 可信绑定是两件事。接收端通过安全 RFCOMM 打开 SoftBus 服务，按 24 字节小端帧头读取，魔数 `0xBABEFACE`，服务 UUID 为 `8ce255c0-200a-11e0-ac64-0800200c9a66`。沿用上游 DeviceManager 与 HiChain EC-SPEKE 交互。成功后只持久化本实例的身份与绑定材料。
2. **建立接收端 GO。** 本实现先通过 `WifiP2pManager` 创建非持久直连组，Android 设备是组主 GO，华为手机加入为 GC。随机生成一组符合 Android 要求的 SSID 和口令。系统回调给出组名、角色、频率、接口名和组主 IPv4，root 脚本再核验接口索引、地址前缀及实际 MAC。遇到已有组、组员或系统隐藏的接口信息时退出。只在实际 GO IPv4 上启动两个独立 TCP 监听端口，用于认证与业务。
3. **复连和邀请。** 经已配对的 BR 蓝牙链路完成 HiChain PSK 握手、加密 NodeInfo 及结束确认。NodeInfo 填入真实业务监听信息。外层模块 11 处理连接控制，13 用于代理会话，14 携带认证帧。内层模块 15 承载直连协商。查询 `30 → 31` 取得对端状态，再以 `8` 发送本次组信息和端口，等待 `9` 确认。结束时尽力发送 `5`。所有 BR 帧由同一个读取循环分发，避免读取竞争。
4. **双通道确认。** 手机回连 GO 的认证端口。P2P TCP 上重新验证已配对设备、对端 UUID、密钥证明、NodeInfo 和链路握手。TCP 远端地址必须与认证消息中的对端地址一致，且位于本次组内。蓝牙确认和 TCP 回连可能乱序，两边都完成才进入共享业务。
5. **通信共享业务。** 复用 `com.huawei.boosterd.autohandshake`、`.signal`、`.user` 会话和受限 RIL v201 流程。消息涉及 `14023` / `4` 初始化、`14005` 网络状态、`14027` / `14026` 激活、请求号 27 的 `5501` / `12001` 数据配置。校验请求关联、蜂窝上下文、IPv4 与 DNS。这里只处理上游数据共享所需消息，不控制接收端的 SIM 或系统基带。
6. **申请手机侧路由。** 用本次 **GO 实际 IPv4** 发 `5502`，检查 94 字节回复与当前本地网络标识、结果字段相符。手机的蜂窝地址、直连手机地址、GO 地址和本地 VPN 地址有不同用途。把它们混用会导致业务阶段看似成功却无法联网。
7. **验证再转发。** 仅在手机同意后，模块核对直连邻居并配置下一跳为该手机。应用经指定源地址与接口，通过手机下发的 DNS 解析 `www.huawei.com`，按主机名和受信 CA 验证 TLS 1.2 或更高版本。只有“开始共享”会在通过后建立 TUN。“验证通路”随后断开，不接管其他应用的流量。

## 数据实际走哪条路

上游的 [SharedModemRuntime 第 9 行](https://github.com/flypigJ/commshare/blob/4906834406aadac195937849d564a86b079ae90c/src/Transport/SharedModemRuntime.cs#L8-L13) 明确区分应用控制消息和内核 IP 流量。[Windows 快速路径](https://github.com/flypigJ/commshare/blob/4906834406aadac195937849d564a86b079ae90c/src/RawIp/RawIpForwarder.cs#L7-L50) 另行用 Wintun、Npcap 处理数据。将 IP 数据塞进 `boosterd.user`，或只做蓝牙配对，都无法替代这一步。

```text
其他 Android 应用
   ↓  IPv4 TCP / UDP
Android VpnService        192.0.2.2/32，MTU 1280
   ↓  TUN 文件描述符
Go + gVisor 用户态网络栈   终止本地流，转接 TCP 连接和 UDP 数据报
   ↓  APK 本身排除在 VPN 外，出站同时约束源地址与接口
策略路由                    仅匹配接收端 UID + 本次 GO 地址
   ↓  通过本组内已认证的手机地址
华为手机 Wi-Fi Direct → 手机的蜂窝数据服务 → 互联网
```

例如实测虚拟接口为 `192.168.251.1/24`，模拟手机为 `192.168.251.2`，应用 UID 为 `10116`。规则 `17557` 只把来自 `192.168.251.1/32` 且 UID 为 `10116` 的请求交给表 `63537`。表内先建直连网段路由，收到 `5502` 成功回执后才添加经 `.2` 的默认路由。上述地址和 UID 仅用于测试，真实连接都要重新读取。

- `IP_UNICAST_IF` 和 `LocalAddr` 同时约束出口，失败时不做无绑定重试。模块再通过 `ip route get` 核实选中的下一跳。该查询只查表，不向测试地址发送数据。
- 不修改 `main` 默认路由，不做全局转发、劫持 DNS、修改 SELinux 或关掉 Android 防火墙。其他应用通过系统同意的本地 VPN 进入转发器。接收端进程自身排除在 VPN 之外，避免递归。
- 仅允许 TUN 中源地址符合本次配置的 IPv4 TCP / UDP，限制并发流数量和空闲时间，拒绝环回、链路本地、多播及当前直连网段。VPN 内不放行 IPv6。系统保留流量、工作资料和其他用户可能仍有不同的网络策略。
- 用户态转接会改变 TCP 分段与时序，额外消耗 CPU 和电量。连接数、吞吐、锁屏稳定性、QUIC、严格私人 DNS、运营商限制与 VPN 唯一出口场景仍需测量。Android 在 VPN 断开后会恢复普通选路。本原型没有断网保护承诺。

## Android 适配与权限

| Windows 依赖或上游能力 | Android 版本 | 代码入口 |
| --- | --- | --- |
| 桌面配对、Windows RFCOMM | 用户选择设备、安全蓝牙套接字、可取消的单读取流 | `App/Radio.cs`、`Core/Rfcomm.cs` |
| Windows DPAPI 和系统身份 | 每台手机独立的本地随机身份，Android Keystore AES-GCM，应用私有不备份目录 | `Core/Profile.cs`、`App/KeyVault.cs` |
| Windows 直连建组、网卡检索 | `WifiP2pConfig.Builder`、异步组信息回调、root 只读核验接口 | `App/GroupOwner.cs`、`Core/GoLink.cs` |
| 协商、身份与手机路由 | 固定上游的 PIN / GO 代码，加入 Android 会话调度 | `tools/reference.py`、`Core/SharingSession.cs` |
| Npcap / Wintun | Android 本地 VPN 和 gVisor TCP/IP 转接 | `App/Tunnel.cs`、`Forwarder/` |
| 系统路由与退出清理 | 固定命令启动 root 子进程，用管道发送有限指令 | `App/RootLease.cs`、`Module/lease.sh` |

运行时只使用经典蓝牙安全连接，不读其他应用的账号材料，不导入 Windows 密钥。Android 隐藏本机蓝牙 MAC 时省略该字段。本地随机身份与 Wi-Fi 组的真实 MAC 各司其职。协议内仍沿用上游的 PC 客户端字段。若手机系统要求厂商证书、特定端侧信息或额外授权，当前实现可能无法通过。

模块在 `LINK` 时核验包名对应 UID、接口地址、掩码、MAC 及路由资源冲突，使用互斥文件锁。`VIA` 只能选择当前直连网段中的邻居。连接期间 APK 约每 5 秒发送一次 `PING`，同时检查 Wi-Fi 组和系统选路。`END`、管道关闭、心跳等待超过 24 秒或正常退出时，脚本仅删除本次自己添加的项目。APK 先停止转发器并关闭 VPN，再结束路由会话，最后仅移除自己创建且组名匹配的组。强制杀死 root 进程无法保证执行 shell 清理，遇到残留时重启。`action.sh` 只做安装和可用性检查。

## 证据与未决问题

在 Android 10 / 15 模拟器上已分别验证系统直连组的建立和回收，并用独立网络命名空间验证普通应用经 TUN、转发库和受限路由完成 TCP / UDP 往返。后者使用一对虚拟网卡替代无线链路，在测试脚本副本里只把允许的包名改为测试 VPN 应用。接收端 APK 不包含这两个测试应用和隔离回显程序。协议测试与虚拟链路测试相互独立。

最优先的真机实验是先完成一次不启用 VPN 的“验证通路”。需要证明 Android 提供的组接口 MAC 和频率能让华为手机入组，手机通过两路认证并接受 `5502`，以 GO 地址发出的普通 TCP / UDP 套接字能收到手机返回的响应。Windows 使用原始帧路径，Android 版改用常规内核套接字。厂商网络服务、防火墙或反向路径检查可能使这项替换失败。届时应在控制通道通过的前提下单独核对回程。不要先改全局默认路由，也不要用禁用 SELinux 的方式掩盖兼容性问题。

测试记录、失败阶段和下一步见 [验证手册](TESTING.md)。上游未见项目级许可证，详见 [NOTICE](../NOTICE.md)。

## 可核对的资料

### 上游代码

- [原项目说明与设备前提](https://github.com/flypigJ/commshare/blob/4906834406aadac195937849d564a86b079ae90c/README.md#第一次连接) · [实际启用的分享开关](https://github.com/flypigJ/commshare/blob/4906834406aadac195937849d564a86b079ae90c/src/Engine/ProductShareSession.cs#L98-L112)
- [SoftBus 帧头与 UUID](https://github.com/flypigJ/commshare/blob/4906834406aadac195937849d564a86b079ae90c/src/Transport/SoftBusFrames.cs#L10-L24) · [交互式配对](https://github.com/flypigJ/commshare/blob/4906834406aadac195937849d564a86b079ae90c/src/Pairing/DeviceManagerPairing.cs#L82-L102) · [持久化绑定](https://github.com/flypigJ/commshare/blob/4906834406aadac195937849d564a86b079ae90c/src/Pairing/DeviceManagerPairing.cs#L228-L255) · [复连认证](https://github.com/flypigJ/commshare/blob/4906834406aadac195937849d564a86b079ae90c/src/Pairing/IndependentAuthentication.cs#L20-L27)
- [GO 的两个实际监听端口](https://github.com/flypigJ/commshare/blob/4906834406aadac195937849d564a86b079ae90c/src/Engine/Program.cs#L230-L258) · [入组协商](https://github.com/flypigJ/commshare/blob/4906834406aadac195937849d564a86b079ae90c/src/Engine/Program.cs#L479-L582) · [GO 消息字段和大小写处理](https://github.com/flypigJ/commshare/blob/4906834406aadac195937849d564a86b079ae90c/src/Transport/WifiDirectGoCodec.cs#L7-L22) · [P2P TCP 身份校验](https://github.com/flypigJ/commshare/blob/4906834406aadac195937849d564a86b079ae90c/src/Transport/P2pTcpAuthenticationServer.cs#L83-L105)
- [应用会话名](https://github.com/flypigJ/commshare/blob/4906834406aadac195937849d564a86b079ae90c/src/Transport/SessionProbe.cs#L46-L50) · [RIL 状态机](https://github.com/flypigJ/commshare/blob/4906834406aadac195937849d564a86b079ae90c/src/Transport/ModemControlState.cs#L47-L115) · [蜂窝配置条件](https://github.com/flypigJ/commshare/blob/4906834406aadac195937849d564a86b079ae90c/src/Transport/DataCallSetup.cs#L8-L34) · [手机路由请求和回执](https://github.com/flypigJ/commshare/blob/4906834406aadac195937849d564a86b079ae90c/src/Transport/PeerRouteConfiguration.cs#L39-L56)

### 平台文档

- Android 官方的 [经典蓝牙连接](https://developer.android.com/develop/connectivity/bluetooth/connect-bluetooth-devices)、[蓝牙权限](https://developer.android.com/develop/connectivity/bluetooth/bt-permissions)、[Wi-Fi Direct](https://developer.android.com/develop/connectivity/wifi/wifip2p)、[建组参数](https://developer.android.com/reference/android/net/wifi/p2p/WifiP2pConfig.Builder) 及 [附近 Wi-Fi 权限](https://developer.android.com/develop/connectivity/wifi/wifi-permissions)。
- Android 官方的 [本地 VPN](https://developer.android.com/develop/connectivity/vpn)、[VpnService.Builder](https://developer.android.com/reference/android/net/VpnService.Builder)、[连接设备型前台服务](https://developer.android.com/develop/background-work/services/fgs/service-types#connected-device) 和 [Android Keystore](https://developer.android.com/privacy-and-security/keystore)。
- [Magisk 模块指南](https://topjohnwu.github.io/Magisk/guides.html) · [KernelSU 模块指南](https://kernelsu.org/guide/module.html) · [gVisor netstack](https://gvisor.dev/docs/architecture_guide/networking/)。
