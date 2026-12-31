# 测试记录与移植边界

[安装与构建](README.md) · [真机测试指南](GUIDE.txt)

## 已完成的验证

1.0.5（构建 6）在 Linux x86-64 上构建并测试，输出目标为 `osx-arm64`。还原仅使用空源和已缓存的锁定包。完整构建在独立网络命名空间内执行，仅有回环接口，无外网路由。

| 检查 | 结果 | 覆盖范围 |
| --- | --- | --- |
| Release 构建 | 4 个项目通过，0 警告、0 错误 | 核心、桌面、协议测试、界面测试 |
| 原生蓝牙 | 21 / 21 | 真实 Objective-C ARC 代码，覆盖延迟销毁、取消、启动失败、迟到与重复回调、已配对列表、停止确认、状态轮询、分阶段超时、服务查询重试、数据缓冲、立即打开和关闭通道 |
| 跨语言蓝牙 | 8 / 8 | C# 通过 P/Invoke 调用原生库，验证设备回调、取消与重试、已开通道、系统错误码、各阶段超时、数据帧回传及关闭 |
| 核心 | 110 / 110 | 帧边界、MTU 分包、并发、取消、超时、手机确认、授权码清理、已配对设备认证、证书请求、压缩、拒绝、配对记录保护、组协商、分阶段授权、地址选择、Darwin 路由查询与临时网关、切换和恢复 |
| 双端会话 | 1 / 1 | 两个本机 IPv4 地址上的 TCP 通信、加密通道、业务流、移动数据请求及撤销 |
| 完全隔离的联调 | 9 / 9 | 7 种完整共享会话，另有真实 UDP DNS 收发与系统解析、真实 TCP 和 TLS 域名及状态码检查 |
| 界面 | 31 / 31 | Avalonia Headless 配合 Skia 渲染主窗口，覆盖浅色、深色、最小窗口、已配对列表与刷新、搜索失败、取消重试、蓝牙通道超时、直接重试配对、身份复验、协议版本、提前授权、手机关闭直连、拒绝、停止、DNS、路由尚未建立、缺少接口、隧道、诊断脱敏及忘记设备 |
| 包结构与完整性 | 通过 | 单文件清单 195 项、5 个 ARM64 Mach-O、系统框架依赖、签名页哈希、权限、资源、ZIP 完整性和执行权限 |

**重复性**　71 项网络与协商测试、28 项身份与配对测试、8 项跨语言蓝牙测试和 8 项常规隔离测试分别额外运行 40 轮，共 4,600 项次。每轮完整共享会话都检查移动数据停用、直连组释放、原网络恢复和配对记录保留。

### 1.0.4 在确认本机地址时显示 OtherRoute

手机指定静态地址时，Mac 刚加入网络，可能还没有到手机的路由。Apple 的 [route 命令](https://github.com/apple-oss-distributions/network_cmds/blob/97e27e6244c16d399bfeb254315ddc5828711c56/route.tproj/route.c#L863-L890) 在处理 `get` 后可以直接返回 0。若内核报告没有表项，命令可能只在[标准错误中警告](https://github.com/apple-oss-distributions/network_cmds/blob/97e27e6244c16d399bfeb254315ddc5828711c56/route.tproj/route.c#L1653-L1665)，其中 [ESRCH 对应 not in table](https://github.com/apple-oss-distributions/network_cmds/blob/97e27e6244c16d399bfeb254315ddc5828711c56/route.tproj/route.c#L642-L655)。旧版丢弃标准错误，把缺少接口信息一律归为 `OtherRoute`。旧版诊断没有记录查询结果，无法仅凭这个错误判断 VPN 是否参与。

**新旧版对照**　在两个干净目录离线编译，各自运行原有的进程读取、路径解析和网络管理代码。测试替身提供模拟接入点和手机邀请。查询命令的退出码为 0，标准输出为空，标准错误为 `route: writing to routing socket: not in table`。网关脚本另在临时目录单独执行，替换全部系统网络工具。两个实验均不修改宿主机网络。

| 同一组模拟输入 | 1.0.4（05f2150） | 1.0.5 |
| --- | --- | --- |
| 普通连接，已加入手机网络，指定静态地址，到手机的路由尚未建立 | `Addressing → Restoring`，`OtherRoute`，未申请授权 | 申请一次地址授权，添加并核对临时地址，到达 TCP 阶段，结束时恢复原网络 |
| 网关脚本，手机已直连，系统明确报告默认路由缺失 | 状态 24，未添加网关 | 状态 0，添加一次，结束时撤销一次 |

[路由测试](Tests/RouteTests.cs)区分了缺失、权限被拒、超时、输出不完整、系统阻止、其他接口和源地址改变。只有明确的缺失结果可作为无路由处理。添加地址后，最多进行 12 次 100 毫秒间隔的复查。路径仍未就绪就撤销改动。普通连接与提前授权均经过带真实 TCP 收发的隔离联调，覆盖初始无路由、临时地址、网关、DNS、模拟上网验证和逆序清理。

[脚本测试](Tests/TemporaryChangeTests.cs)执行实际 POSIX 控制流程。只有确认已成功添加临时网关，退出时仍能核对相同 Wi-Fi 接口、网关和静态路由标记，才尝试撤销。若 macOS 在授权期间配置了网关，必须重新核对默认路由和公网目标。应用不会把它登记为自己的临时网关。

**诊断格式 5**　路由相关事件增加可选的 `Route`。其中 `Target` 取值为 `Phone`、`Default`、`Internet`、`Dns` 或 `Website`。`State` 只保留结果分类，例如 `Missing`、`NoInterface`、`Tunnel` 或 `OtherGateway`。在准备静态地址时，`Missing` 可能是预期状态。只有最终出现 `RouteMissing` 才表示所需路径未建立。诊断中没有实际地址、接口名称、路由表或命令输出。

### 1.0.3 管理员授权后停止

旧版“正在确认本机地址 / LinkLost”既可能是手机结束直连，也可能是单次 Wi-Fi 读取不完整，或确实切换了接入点。仅凭旧版截图不能确定具体原因。下面的实验在两个版本运行相同的模拟输入和实际 C# 地址配置逻辑，等待时间由测试时钟累计，不包括系统对话框、网络扫描和真实设备用时。

| 离线场景 | 1.0.3（eec6446） | 1.0.4 |
| --- | --- | --- |
| 手机指定静态地址，网卡尚未配置 | 等待 4,000 ms 才请求授权 | 立即准备指定地址 |
| DHCP 实际地址与建议地址不同 | 等待 4,000 ms，申请并添加额外地址 | 使用已分配地址，无管理员请求 |
| 允许临时地址后有一次读不到 BSSID | `LinkLost` | 150 ms 后重读成功，进入 TCP 阶段 |
| 授权期间切换至其他接入点 | 已尝试添加地址，显示 `LinkLost` | 不写入地址，显示 `NetworkChanged`，保留新网络 |

[OpenHarmony 7.0 的 IsNeedDhcp](https://github.com/openharmony/communication_dsoftbus/blob/7aa1de055a281d0a1279a6f76f3cf397e1ec9b4a/core/connection/wifi_direct_cpp/processor/p2p_v1_processor.cpp#L1748-L1762) 在客户端地址为空或第五个配置字段为 `1` 时要求 DHCP。[等待客户端和认证的计时器](https://github.com/openharmony/communication_dsoftbus/blob/7aa1de055a281d0a1279a6f76f3cf397e1ec9b4a/core/connection/wifi_direct_cpp/processor/p2p_v1_processor.h#L44-L48)各为 10 秒。此处用作互操作参考，商用 HarmonyOS 7 的时限可能不同。

**隔离联调**　在仅有回环接口的命名空间内配置两个私有 IPv4 地址。测试依次覆盖已有协商地址、DHCP 返回其他地址、提前授权后添加静态地址、等待授权期间 DHCP 完成，以及真实等待 12 秒才批准的提前授权。在最后一项中，放行前蓝牙未打开、手机未收到建组请求、地址写入次数为零。批准后经过完整的模拟手机认证、网络开通和撤销。另有加密控制消息测试让模拟手机在等待授权时主动结束直连，验证返回 `GroupClosed` 并取消未执行的改动。

**权限边界**　[TemporaryChange.cs](Core/Platform/TemporaryChange.cs) 将系统授权与执行分开。应用只通过随机私有目录中的空子目录传递状态。提前授权可在指定 Wi-Fi 网卡上添加一次经两端校验的私有 /24 IPv4 主机地址。辅助进程独立检查地址格式和范围，不执行用户目录中的文件。其他改动只能按预先固定的网关或 DNS 计划执行。应用撤销存活标志或进程消失后，脚本尝试清理本次更改。测试在无特权的 POSIX shell 中运行相同的控制逻辑并替换所有网络命令。未在 Linux 上执行 macOS 授权框、AppleScript、CoreWLAN 或实际改网命令。

**诊断格式 4**　`Address` 只保留 `DhcpRequested`、`HasProposal`、`Preauthorized`、`ElapsedMs` 和 `Source`。耗时从开始确认地址起算。来源为手机建议且已存在的地址（`Proposed`）、系统选中的其他动态地址（`Dhcp`）或程序临时添加的地址（`Temporary`）。未选定时为空。实际 IP、Wi-Fi 名称、硬件地址、授权内容和命令输出均不写入诊断。

### 1.0.2 身份复验回归

1.0.2 在“正在重新连接并确认身份”时显示 `AdditionalProof`，表示已完成首次绑定交换，未能在新连接上完成身份复验。旧版将多种不支持的情况合并为一个错误，无法仅凭这个提示确定手机的真实要求。

**协议依据**　[OpenHarmony 7.0 的身份交换与证书处理](https://github.com/openharmony/communication_dsoftbus/blob/7aa1de055a281d0a1279a6f76f3cf397e1ec9b4a/core/authentication/src/auth_session_json.c#L3004-L3075)中，`IS_NEED_PACK_CERT` 的方向是请求对端在可用时附带自身设备证明。公开实现允许不具备该能力的设备不附带证明。接收端保留未获硬件认证的状态。是否接受连接由手机决定。商业版 HarmonyOS 7 的策略可能不同。

**Mac 的处理**　[共享校验逻辑](Core/Protocol/PeerAuthentication.cs)只在 SoftBus 100 或 101、`authVersion` 2 或 3、设备和账号承诺字段齐全时按此可选扩展处理请求。Mac 不发送华为硬件证书，也不声明硬件认证等级。无法核验的实际证书链、版本不匹配或手机明确拒绝都会终止认证。双方仍须完成独立配对证明。只有经过完整性校验的设备信息与身份、用户、版本及相应哈希匹配，并收到手机确认后才能保存配对或开始共享。原配对记录在验证失败时保持不变。

| 使用相同的测试对端分别运行 | 1.0.2（831190c） | 1.0.3 |
| --- | --- | --- |
| 旧版普通连接 | 验证通过 | 验证通过 |
| 可选证书请求，手机接受普通配对 | AdditionalProof | 验证通过 |
| 同上，允许双向 gzip | AdditionalProof | 压缩与验证通过 |
| 账号与身份交换记录不符 | AdditionalProof | NodeValidation，停止 |
| 手机在证明阶段返回 16387 | AdditionalProof | PeerRejected，保留 16387 并停止 |
| 未支持的认证版本 | AdditionalProof | PeerAuthVersion，停止 |

对照组使用合成数据，后五组都有证书打包请求。旧版均在第一条身份消息后停止。表中返回码属于模拟场景。[OpenHarmony DeviceAuth 错误定义](https://github.com/openharmony/security_device_auth/blob/OpenHarmony-7.0-Release/interfaces/inner_api/device_auth_defines.h)将 16387 定义为不支持当前版本。

**压缩兼容性**　双方通过 `supportInfoCompress` 协商。接收端先校验加密消息，随后按标志解压 gzip，展开上限为 256 KiB。共享的 Windows 调用默认仍关闭压缩。另以 [OpenHarmony 7.0 的 lnn_compress.c](https://github.com/openharmony/communication_dsoftbus/blob/7aa1de055a281d0a1279a6f76f3cf397e1ec9b4a/core/bus_center/utils/src/lnn_compress.c) 原文件和系统 zlib 进行独立互读，使用本地内存、日志和错误码适配。蓝牙及 Wi-Fi 两种链路各覆盖两个认证版本和十种数据长度，共 40 组，80 个方向检查通过。该实验只验证压缩格式。

**从格式 3 保留的认证字段**　`Auth` 有以下字段。故障事件保留最近一次认证阶段，手机返回码仍放在 `Result`，macOS 码仍放在 `NativeCode`。

| 字段 | 含义 |
| --- | --- |
| Link、Step | Bluetooth 或 WiFi，及 Identity、Capabilities、Challenge、Proof、NodeInfo、CloseAck、Verified 之一 |
| PeerVersion、SoftBusVersion | 对端认证版本和 SoftBus 版本 |
| CertificateRequested | 对端是否请求附带本机设备证明。单独为 true 无法判定手机拒绝了配对 |
| SupportsCompression、NodeCompressed | 对端是否支持压缩、本次收到的设备信息是否标为压缩。尚未到达对应阶段时为 null |

### 1.0.1 配对超时回归

旧版将连接手机、查询服务和打开 RFCOMM 通道放在同一个 22 秒等待中。导出的 `OpeningRadio → Failed / RadioOpen` 无法区分这三个环节，也无法区分系统蓝牙配对与应用内配对。一次设备搜索耗时约 23 秒，符合旧版等待上限。另一次搜索被取消，约 900 毫秒后发起配对。

**对照实验**　使用旧版 `a8b8f80` 和 1.0.2 的真实 C# 及 Objective-C 代码，在相同测试替身上模拟取消搜索，900 毫秒后连接，服务查询成功，系统返回已打开的 RFCOMM 通道但没有发送完成通知。旧版约 22 秒后返回 `RadioOpen`，新版核对通道所属设备、通道号、回调接收者、打开状态和 MTU 后继续。实验验证的是一种能造成同样超时的情况，无法据此确定真实手机当时的蓝牙状态。

| 阶段 | 1.0.2 的处理 |
| --- | --- |
| `WaitingForInquiry` | 附近搜索请求时长为 8 秒，连同名称更新最多等约 12 秒。取消后等系统确认搜索完全停止。若通知丢失，2.5 秒后解除委托再继续。 |
| `LinkingRadio` | 使用系统的经典蓝牙连接状态。未连接时异步发起连接，最多约 10 秒。已连接的手机直接进入服务查询。 |
| `QueryingService`、`TargetingService` | 常规 SDP 查询没有给出匹配结果时，可按通信共享服务 UUID 定向查询一次，每轮最多约 8 秒。仅使用所选手机上匹配服务给出的有效通道号。 |
| `OpeningRfcomm`、`RadioReady` | 同时处理完成回调和实际通道状态。已连接时无需等重复通知，未打开时最多等约 10 秒。通道打开后仍需手机确认或已配对身份验证。 |

原生阶段按约 250 毫秒间隔复查。若服务查询通知迟到，可以使用本次更新的匹配记录。对系统已配对且仍连接的手机，也允许使用最近 60 秒内更新的匹配记录，至少等待 2 秒再采用。应用不会猜测通道号。所有阶段另有托管层总超时，防止系统队列不再响应。直接点“重试配对”会新建连接请求，过期回调不能完成新请求。

苹果公开接口参考包括 [停止完成通知](https://developer.apple.com/documentation/iobluetooth/iobluetoothdeviceinquirydelegate/deviceinquirycomplete%28_%3Aerror%3Aaborted%3A%29)、[设备连接和服务发现](https://developer.apple.com/documentation/iobluetooth/iobluetoothdevice) 及 [RFCOMM 通道](https://developer.apple.com/documentation/iobluetooth/iobluetoothrfcommchannel)。

### 1.0.0 蓝牙搜索闪退回归

旧版报告中，主线程在 `-[IOBluetoothDeviceInquiry dealloc]` 调用 `objc_retain` 时出现 `EXC_BAD_ACCESS`。该类的 `delegate` 使用 `assign`。旧版在正常完成时先清空搜索对象引用，后续清理无法再解除委托。若系统随后才释放搜索对象，就可能访问已经销毁的会话。

在 [原生测试](NativeTests/InquiryTests.m) 中，测试替身保留搜索对象直到应用完成回调，同时用弱引用观测委托是否仍存活。将旧版 `56387f5` 的 [Bluetooth.m](Native/Bluetooth.m) 按同样顺序运行，观测到 1 次销毁，委托未解除且已失效。测试不解引用失效指针，无法判断苹果框架中出错的具体字段。

1.0.2 保留了 1.0.1 的常驻搜索委托，按对象区分迟到事件。取消时先把搜索对象交给独立的清理流程，在停止确认或清理期限到达后解除委托并释放。正常完成无需再次调用 `stop`。本轮测试释放了 2,014 个搜索对象，其中 2,000 次交替执行完成和取消，失效委托为 0。即便模拟框架拒绝解除委托，委托也保持有效。原生单独测试启用了 AddressSanitizer 和 UndefinedBehaviorSanitizer。跨语言测试运行在独立的 .NET 进程中，不加载检测器。

**真机复测**　首次连接页点“搜索附近手机”，等待整轮搜索结束。再点“重新搜索”，中途停止并再次搜索，选择手机进入配对。若手机已与 macOS 配对，也可直接点“系统已配对设备”，该入口只读取系统列表。已完成应用内配对的用户无需为复测删除记录。

### 哪些部分由测试替身提供

- 蓝牙设备、手机、钥匙串、无线网卡状态和管理员权限均由本地测试替身提供。签名校验和已配对身份交换使用原协议实现和测试进程临时生成的身份。测试没有读取真实手机或用户的密钥。
- 首次配对测试使用一次性六位码，在内存中完成手机确认、双方证明、签名绑定和新连接上的身份复验。也覆盖拒绝、身份变化、输入校验、取消和群组通道失败。另一项完整共享联调从已配对的测试身份开始。实际手机弹窗、授权持久化及硬件重连仍需真机验证。
- 隔离会话通过 `MobileClient.ConnectAsync` 进入，使用手机模拟器返回的地址与动态端口。P2P、TCP Direct、信令和用户通道通过 TCP 实际收发。移动网络状态检查由测试替身提供，不代表已经取得运营商出口。
- 另两项隔离测试分别启动本地 DNS 和 HTTPS 服务。HTTPS 使用一次性的 localhost 测试证书，只在隔离测试进程中信任测试 CA。验证正确域名通过、错误域名被拒绝、503 不能作为联网成功。系统信任库保持原样。
- 回滚测试在 POSIX shell 执行实际控制流程，使用测试函数替代系统网络命令，覆盖正常结束、终止信号、执行失败和外部网络更改。没有调用真实 Mac 的路由、定位或 Wi-Fi 服务。

## 复现

默认的 `bash Mac/Build/build.sh` 会跑核心与界面测试。Mac 上还会自动运行原生及跨语言蓝牙测试。测试均不依赖手机。第一次访问软件源后，可用 `--offline` 禁止远端还原。可在 Release 编译后单独运行。

```bash
dotnet Mac/Tests/bin/Release/net10.0/CommShare.Tests.dll
dotnet Mac/Tests/bin/Release/net10.0/CommShare.Tests.dll "Route /" "Address /" "Approval /" "Rollback /" "Group /" "Station /"
dotnet Mac/Tests/bin/Release/net10.0/CommShare.Tests.dll "Auth /" Pairing Trust
dotnet Mac/UiTests/bin/Release/net10.0/CommShare.UiTests.dll Mac/out/screens
CS_SANITIZE=1 bash Mac/Build/test-bluetooth.sh "$PWD/Mac/Tests/bin/Release/net10.0/CommShare.Tests.dll"
python3 -I Mac/Build/verify.py Mac/out/CommShare.app
```

在允许非特权用户创建独立网络命名空间且安装了 util-linux、iproute2 的 Linux 上，可运行 `bash Mac/Build/test-isolated.sh` 复现八项常规隔离测试。加上 `CS_SLOW_APPROVAL_TEST=1` 可同时验证等待 12 秒才批准的场景。脚本只在新命名空间的回环接口配置临时地址，退出时一并释放。若要复现包含全部 180 项测试的断网构建，先准备好锁定依赖、.NET 10 SDK、Zig 0.14.1 以及 apple-codesign 0.29.0 的 `rcodesign`。可通过 `ZIG` 和 `RCODESIGN` 指定可执行文件路径。

Linux 上的蓝牙测试额外使用 Clang 19 和 [libobjc2 v2.3](https://github.com/gnustep/libobjc2/tree/v2.3)。将 `CS_OBJC_ROOT` 指向包含 `include/objc` 与 `lib/libobjc.so` 的安装目录，必要时设置 `CLANG`。未设置该目录的 Linux 构建会跳过 29 个原生及跨语言测试。Apple 平台使用系统 Objective-C 运行时和 Foundation。两种平台都将 [Bluetooth.m](Native/Bluetooth.m) 原样编译到单独的测试目标中，使用测试专用的蓝牙接口和可手动推进的队列。

```bash
export CS_LOCAL_PAIR_TEST=1 CS_ISOLATED_TEST=1 CS_SLOW_APPROVAL_TEST=1
export CS_SANITIZE=1 CS_OBJC_ROOT="${CS_OBJC_ROOT:?请先指定 libobjc2 安装目录}"
unshare --user --map-root-user --net /bin/sh -ec '
  ip link set dev lo up
  ip address add 192.168.49.2/24 dev lo
  ip address add 192.168.49.1/24 dev lo
  exec bash Mac/Build/build.sh --offline
'
```

`CS_LOCAL_PAIR_TEST=1` 需要同机两个不同的私有 IPv4 地址。上面的命令把它们限制在独立回环网络。`CS_ISOLATED_TEST=1` 会额外运行隔离测试。不要把上述地址直接配置到日常使用的主机网卡上。

### 交叉构建与签名

- [native.py](Build/native.py) 在 macOS 使用 Apple SDK 和 Clang，在 Linux 使用 Zig 的 Darwin libc、[公开接口声明](Native/DarwinABI.h) 和仅含导入符号的链接描述。生成物运行时调用 macOS 的实际系统框架。本轮还用 PyObjC 的 ARM64 SDK 元数据核对了跨平台声明里的 95 个 Objective-C 方法签名和相关必需委托回调，属于静态核对。
- [package.py](Build/package.py) 将运行时和托管组件发布为自包含 ARM64 程序，裁取各依赖的 ARM64 架构并进行本地临时签名。无测试组件、.NET SDK、开发者证书或私钥随包发布。
- [verify.py](Build/verify.py) 独立检查 Mach-O、签名代码页和资源封印。rcodesign 0.29.0 的 CMS 校验不适用此临时签名。原生构建额外执行 `codesign --verify --deep --strict` 和 `--self-check`。本轮未运行 Apple 的系统签名验证或公证服务。

## 真机需确认的环节

| 阶段或错误码 | 应核对的行为 |
| --- | --- |
| 首次启动、系统权限 | macOS 是否允许打开应用、授予蓝牙、定位和本地网络权限，钥匙串是否能正常保存及读取。 |
| RadioLink、RadioLinkTimeout | 核对两端的蓝牙设置、手机是否可连接及系统配对提示。 |
| ServiceTimeout、ChannelTimeout、RadioOpen | 核对最后完成的阶段及 `NativeCode`。确认手机启用了通信共享，结束其他共享客户端后可直接重试。 |
| Service、PairRefused、AdditionalProof | 手机可被发现，通信服务可用。确认手机是否允许独立配对。 |
| PeerRejected、PeerAuthVersion、Certificate | 核对手机端提示，导出诊断保留最后一步、版本和手机返回码。 |
| NodeCompression、NodeValidation、AuthRuntime | 核对设备及诊断中的 Auth 对象。不要提供原始数据包、账号、证书或配对码。 |
| GroupRejected、GroupTimeout、GroupInvalid | 手机是否愿意作为组主机返回可用配置。关闭其他直连、投屏和个人热点任务后重试。 |
| NetworkMissing、NetworkMismatch、Associate | 手机临时网是否对普通 Wi-Fi 客户端可见，接入点、频段、WPA2 及关联是否符合邀请。 |
| AuthorizeAhead、AuthorizeAddress、AdminDenied、AdminTimeout | 先授权模式下，手机应在 Mac 完成授权后才收到连接请求。普通模式无需地址调整时不应弹窗。 |
| GroupClosed、WifiDetached、WifiUnconfirmed、NetworkChanged | 分别核对手机是否主动关闭、网卡失去关联、定位权限不足或接入点确实变化。 |
| DhcpTimeout、AddressSetup、AddressLost、HelperExited | 查看最后一步和诊断中的地址模式、耗时和来源，核对网卡、临时地址和路由。 |
| LocalNetwork、LinkAuthentication、DataChannel | Mac 入站和本地网络许可、实际无线网卡地址、手机二次认证和反向业务连接。 |
| MobileDeclined、RouteDenied | 手机能否使用移动数据并接受当前源地址。 |
| OtherRoute、AddressConflict | 查看具体检查目标和原因，按提示核对隧道、网卡、网关、子网或源地址。 |
| RouteMissing、RouteUnreadable、RouteBlocked | 查看 `Route.Target` 与 `Route.State`。区分配置后的路径缺失、结果不可读和系统明确阻止。 |
| RouteSetup | 核对临时网关是否获得系统授权，默认出口是否由手机提供。 |
| Dns、Https | 链路已建立但联网验证仍失败时，核对手机流量、DNS 和系统时间。新开网页复核，必要时重新验证。 |
| Restore | 停止、拔掉手机网络或意外退出后，检查原 Wi-Fi、地址、网关及 DNS 恢复情况。手动选择新网络后确认它被保留。 |

## 代码结构与依据

- [Core/Protocol](Core/Protocol) 适配独立配对、已配对认证与双向业务会话，沿用上游 [协议](../src/Protocol)、[密码组件](../src/Crypto) 和 [传输层](../src/Transport) 的可移植部分。
- [PhoneGroup.cs](Core/Session/PhoneGroup.cs) 参考上游 [PeerGoProbe](../src/Engine/PeerGoProbe.cs) 的组角色与字段。收到已认证的手机邀请后，核对双方地址、网络名称、BSSID、端口和频段，再进入系统关联。
- [Native](Native) 对接 [IOBluetooth](https://developer.apple.com/documentation/iobluetooth)、[CoreWLAN](https://developer.apple.com/documentation/corewlan)、[Core Location](https://developer.apple.com/documentation/corelocation)、[Keychain Services](https://developer.apple.com/documentation/security/keychain-services) 和 [SMAppService](https://developer.apple.com/documentation/servicemanagement/smappservice)。
- [Station.cs](Core/Network/Station.cs) 选择可用控制地址，单独确认系统实际数据源地址，网络变更按会话记录并逆序撤销。[InternetCheck.cs](Core/Network/InternetCheck.cs) 对未绑定出口的连接检查系统选择的源地址、DNS、证书和 HTTP 响应。
- [App](App) 为中文桌面和菜单栏。[Tests](Tests)、[NativeTests](NativeTests) 与 [UiTests](UiTests) 包含离线测试替身，发行包不含模拟手机或模拟联网模式。
