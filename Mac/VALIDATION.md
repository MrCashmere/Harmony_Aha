# 测试记录与移植边界

[安装与构建](README.md) · [真机测试指南](GUIDE.txt)

## Aha 的回归范围

手动蓝牙发起和 Wi-Fi 兼容模式有不同的先后顺序。调试时应区分已认证的信令、移动数据批准、数据通道、手机路由批准和系统联网验证。只有最后一项通过，界面才显示正在使用手机网络。

- **认证与角色协商**　[PhoneInvitationTests.cs](Tests/PhoneInvitationTests.cs) 覆盖重复询问、邀请早到、身份不符、拒绝和取消。参考 OpenHarmony 的 [V1 协商流程](https://github.com/openharmony/communication_dsoftbus/blob/7aa1de055a281d0a1279a6f76f3cf397e1ec9b4a/core/connection/wifi_direct_cpp/processor/p2p_v1_processor.cpp#L933-L1015)。接到客户端能力询问时回复客户端信息，只有相符的组主邀请才触发入组。应用不主动再创建一条竞争链路。
- **信令和数据**　[Integration.cs](Tests/Integration.cs) 用合成对端覆盖先信令、后建组，以及先邀请、后信令。接纳数据通道需要明确的激活成功答复和经过验证的 Wi-Fi 链路。初始应用结束与移动数据拒绝分别处理。
- **路由与 DNS**　[RouteTests.cs](Tests/RouteTests.cs) 和 [NetworkTests.cs](Tests/NetworkTests.cs) 验证临时控制地址、迟到的 DHCP 租约、出口变化、DNS 失效、授权竞争和逆序恢复。候选 DNS 的单独验证不能替代系统解析与两站点 HTTPS 检查。
- **界面和打包**　[界面测试](UiTests/Program.cs) 检查标题、默认发起方式、取消、重试与权限提示。[打包校验](Build/verify.py) 核对程序集、架构、签名资源与许可文件。构建输出和测试截图保留在忽略目录。

下文为历史版本的验证说明。历史用例和旧版默认选项不代表当前版本的操作步骤。

## 旧版验证记录

1.0.11（构建 12）在 Linux x86-64 上构建并测试，输出目标为 `osx-arm64`。还原仅使用空源和已缓存的锁定包。完整构建在独立网络命名空间内执行，仅有回环接口，无外网路由。

| 检查 | 结果 | 覆盖范围 |
| --- | --- | --- |
| Release 构建 | 4 个项目通过，0 警告、0 错误 | 核心、桌面、协议测试、界面测试 |
| 原生蓝牙 | 24 / 24 | 真实 Objective-C ARC 代码，覆盖延迟销毁、取消、启动失败、迟到与重复回调、已配对列表、停止确认、状态轮询、分阶段超时、服务查询重试、首包早到、缓冲上限、立即打开和关闭通道 |
| 跨语言蓝牙 | 9 / 9 | C# 通过 P/Invoke 调用原生库，验证设备回调、取消与重试、已开通道、系统错误码、各阶段超时、首帧拆分、数据帧回传及关闭 |
| 核心 | 164 / 164 | 帧边界、MTU 分包、并发、取消、超时、手机确认、授权码清理、已配对设备认证、证书请求、压缩、拒绝、配对记录保护、组协商、组复用与释放、通道时序与回连、分阶段授权、地址选择、Darwin 路由查询与临时网关、切换和恢复 |
| 双端会话 | 2 / 2 | 两个本机 IPv4 地址上的 TCP 通信、加密通道、业务流、移动数据请求及撤销，配置通知与路由请求并发到达 |
| 完全隔离的联调 | 101 / 101 | 99 种共享流程，包含蓝牙与 Wi-Fi 回连、先后顺序变化、真实超时、拒绝与回滚。另有 UDP DNS 解析及 TCP 和 TLS 域名与状态码检查 |
| 界面 | 64 / 64 | Avalonia Headless 配合 Skia 渲染主窗口，覆盖浅色、深色、最小窗口、已配对列表与刷新、搜索失败、取消重试、蓝牙通道超时、直接重试配对、身份复验、协议版本、提前授权、单次蓝牙请求、手机与网络不可达、手机关闭直连、拒绝、停止、DNS、路由尚未建立、缺少接口、隧道、回连等待、信令拒绝、移动数据与用户通道错误、诊断脱敏、隐藏窗口后的自动连接、设置保存失败及忘记设备 |
| 包结构与完整性 | 通过 | 单文件清单 195 项、5 个 ARM64 Mach-O、系统框架依赖、签名页哈希、权限、资源、ZIP 完整性和执行权限 |

**重复性**　164 项核心、24 项原生蓝牙、9 项跨语言蓝牙、2 项双端会话和 84 项常规隔离测试各额外执行 40 轮，共 11,320 项次。每轮都在独立进程中运行。另用系统命令替身，在 sh、bash 的 POSIX 模式和 zsh 的 sh 模式下分别验证 52 个授权脚本场景。三种解释器合计 156 项次，不修改宿主机网络。

**ARM64 蓝牙队列**　将原生蓝牙代码和测试替身分别按两种优化级别交叉编译。Linux ARM64 上的 libobjc2 在优化测试替身时会额外复制入队的栈块，导致模拟搜索对象未按时释放。8 种编译组合将问题定位到测试队列。测试替身现在只由队列和定时器的强引用槽保存回调。正式版继续使用系统调度队列。两种架构上分别验证了 2,014 次模拟搜索对象释放，未出现悬空委托。

**补充验证**　保持正式版的等待上限不变，只调整模拟手机的回包时间。9 个涉及批准、拒绝与通道先后顺序的场景分别按 1、12、45、275、600、900、1,100 毫秒执行。界面另在 575 × 605 和 920 × 760 两种窗口尺寸下分别执行浅色、深色全流程。

**快速返回的设备列表**　扩展界面测试暴露了一个时序问题。后台查询有时在主线程开始等待前就已完成，导致排队中的设备结果被当成旧搜索结果丢弃。用立即返回的模拟列表连续查询 15,000 次，修复前有 99 次丢失，修复后同样的测试没有丢失。现在正常完成与异常结束都会先处理已排队的界面更新，再结束本次操作。界面测试中另有 256 次空列表与非空列表交替刷新，并保留旧搜索迟到结果的检查。

**两条链路交叉返回**　隔离测试发现，蓝牙与 Wi-Fi 先后申请复用同一组连接时，手机可能在 Mac 写入 Wi-Fi 答复的操作返回前就继续发起请求。旧的记录顺序偶尔会漏掉其中一条路径。新增内存流测试，在写出答复时检查复用与端口请求是否已经记录。现在两条链路都会先检查请求、记录路径，再发送答复。诊断只表明已接到有效请求，不能据此断定手机已收到答复。

### 1.0.11 的五轮回归

**结论**　初始应用握手和移动数据授权分属不同阶段。现场记录中，蓝牙和临时 Wi-Fi 身份验证都已完成，返回的组主地址与当前直连一致。蓝牙初始通道在握手后约 0.72 秒关闭，未见应用确认、拒绝码、同组请求、端口请求或回连。25 秒等待期结束后，应用进入恢复流程。该次系统防火墙检查为关闭。前一次隧道路由冲突发生在预检，不能解释后来这次超时。这些现象无法确定手机有没有尝试回连，也无法确定商用系统的内部决定。

| 轮次 | 重点 | 结果 |
| --- | --- | --- |
| 1 | 历史诊断与故障阶段 | 逐次核对搜索、配对、管理员授权、临时地址、默认路由、初始握手和共享确认。用新版界面逻辑回放 6 份诊断中 281 条事件的阶段、错误、路由与通道字段。旧格式缺失的状态不当作已观测事实。末尾仍在等待的一次没有计为超时。 |
| 2 | Windows 与公开协议 | 将上游固定到 [5bb2746](https://github.com/flypigJ/commshare/tree/5bb2746f5bf7fa8924cd1d3c3e5f9a7dc5f56561)。共 297 组报文逐字节相同，187 项字段或约定相同。差异和适用范围见下表。 |
| 3 | 真实收发顺序 | 在隔离的回环网络上，让模拟手机提前请求回连、重复邀请、同时通过两条链路协商。分别验证初始连接先关和信令先到。对临界时序只控制模拟端，保持应用超时不变。 |
| 4 | 拒绝、无回包与恢复 | 两种管理员授权时机各对照 19 个场景。覆盖明确拒绝、无有效错误码、提前关闭、完全无回连。检查只发一次、原有配对不变、恢复原网络以及不误报联网。 |
| 5 | 提示、升级与交付 | 核对格式 11 的导出字段和自动连接暂停条件，检查明暗两种主题。将两版核心库生成的模拟配对记录双向读回，每个方向 100 次。对解压后的应用验证签名、原生接口、权限、资源、执行位和托管方法。 |

#### 逐段对照

| 检查点 | 来源和区别 | 本版处理 |
| --- | --- | --- |
| 组角色 | Windows [产品入口](https://github.com/flypigJ/commshare/blob/5bb2746f5bf7fa8924cd1d3c3e5f9a7dc5f56561/src/Engine/ProductShareSession.cs#L94-L105)使用[电脑组主](https://github.com/flypigJ/commshare/blob/5bb2746f5bf7fa8924cd1d3c3e5f9a7dc5f56561/src/Engine/OwnedWifiDirectGroup.cs#L44-L66)。[手机作组主的实验路径](https://github.com/flypigJ/commshare/blob/5bb2746f5bf7fa8924cd1d3c3e5f9a7dc5f56561/src/Engine/PeerGoProbe.cs#L14-L35)与 Mac 拓扑相近。 | [组请求和邀请解析](Core/Session/PhoneGroup.cs)与上游在共同支持的 160 个非零频率输入和频率未知时比对请求。另对 160 份静态邀请逐字段比对。DHCP、网络变更及本机恢复由 Mac 实现。频率输入检查不代表硬件支持全部信道。 |
| 关联后的地址 | 上游[重新读取已关联网卡](https://github.com/flypigJ/commshare/blob/5bb2746f5bf7fa8924cd1d3c3e5f9a7dc5f56561/src/Engine/PeerGoProbe.cs#L95-L112)。OpenHarmony 7 的[握手处理](https://github.com/openharmony/communication_dsoftbus/blob/7aa1de055a281d0a1279a6f76f3cf397e1ec9b4a/core/connection/wifi_direct_cpp/processor/p2p_v1_processor.cpp#L1301-L1333)按已认证设备标识查找连接，使用 `KEY_GC_IP`。 | [站点检查](Core/Network/Station.cs)与[连接流程](Core/Session/Sharing.cs)使用当前地址生成 Wi-Fi 设备信息和命令 13。保留蓝牙预约地址。用公开实现解析握手，9 项均找到模拟链路并更新地址。 |
| 重复邀请与复用 | [组主处理邀请答复](https://github.com/openharmony/communication_dsoftbus/blob/7aa1de055a281d0a1279a6f76f3cf397e1ec9b4a/core/connection/wifi_direct_cpp/processor/p2p_v1_processor.cpp#L1453-L1487)和[处理复用答复](https://github.com/openharmony/communication_dsoftbus/blob/7aa1de055a281d0a1279a6f76f3cf397e1ec9b4a/core/connection/wifi_direct_cpp/processor/p2p_v1_processor.cpp#L1211-L1249)都按[链路表中的地址](https://github.com/openharmony/communication_dsoftbus/blob/7aa1de055a281d0a1279a6f76f3cf397e1ec9b4a/core/connection/wifi_direct_cpp/data/link_manager.cpp#L104-L119)查找。 | [连接占用记录](../src/Transport/OwnedP2pLinkLease.cs)仅承认本次预约和该网卡实际关联的地址。必须核对手机、组、接入点、口令、频率、端口、地址和存活状态。命令 9、31、19 在确认的占用期使用相同地址。释放后保留原预约。公开实现连续查找在中间版本为 4/8，修正后为 8/8。 |
| 端口复用能力 | [交换监听端口](https://github.com/openharmony/communication_dsoftbus/blob/7aa1de055a281d0a1279a6f76f3cf397e1ec9b4a/core/transmission/trans_channel/tcp_direct/src/trans_tcp_direct_p2p.c#L885-L932)时按 IP 记录。当前路径中，[TCP 直连握手成功](https://github.com/openharmony/communication_dsoftbus/blob/7aa1de055a281d0a1279a6f76f3cf397e1ec9b4a/core/transmission/trans_channel/tcp_direct/src/trans_tcp_direct_message.c#L1035-L1054)后才[关联网络标识](https://github.com/openharmony/communication_dsoftbus/blob/7aa1de055a281d0a1279a6f76f3cf397e1ec9b4a/core/bus_center/lnn/lane_hub/lane_manager/src/lnn_lane_link.c#L1289-L1377)。[复用选择](https://github.com/openharmony/communication_dsoftbus/blob/7aa1de055a281d0a1279a6f76f3cf397e1ec9b4a/core/bus_center/lnn/lane_hub/lane_manager/src/lnn_select_rule.c#L230-L247)另查双方能力。 | [能力声明](../src/Transport/LocalP2pServiceProfile.cs)区分可用的直连链路和缓存端口。用公开实现对照两版，各执行 12 次。蓝牙发起的 6 次都没有建立端口映射，1.0.10 仍声明可复用，1.0.11 不再声明。Wi-Fi 发起的 6 次都建立了映射。 |
| 早到的回连 | 手机收到 Wi-Fi 设备信息后，可能在最后一次认证确认前通过蓝牙请求端口或复用。 | [蓝牙回连处理](Core/Session/PhoneCallbacks.cs)在绑定证明通过后允许请求等候最多 1.2 秒。只有完整认证成功、发出握手消息并注册本次监听器后才能答复。等待超时不提供端口，后续已验证请求可正常处理。 |
| 初始应用与拒绝 | 上游[打开应用并等待状态](https://github.com/flypigJ/commshare/blob/5bb2746f5bf7fa8924cd1d3c3e5f9a7dc5f56561/src/Transport/PairedSharingSession.cs#L47-L83)。公开实现[区分握手中重置与已建立通道关闭](https://github.com/openharmony/communication_dsoftbus/blob/7aa1de055a281d0a1279a6f76f3cf397e1ec9b4a/core/transmission/trans_channel/proxy/src/softbus_proxychannel_manager.c#L1862-L1888)，[核对通道身份](https://github.com/openharmony/communication_dsoftbus/blob/7aa1de055a281d0a1279a6f76f3cf397e1ec9b4a/core/transmission/trans_channel/proxy/src/softbus_proxychannel_manager.c#L1892-L1938)并[解析错误](https://github.com/openharmony/communication_dsoftbus/blob/7aa1de055a281d0a1279a6f76f3cf397e1ec9b4a/core/transmission/trans_channel/proxy/src/softbus_proxychannel_message.c#L1505-L1528)。 | [蓝牙打开流程](../src/Transport/BrProxyInitial.cs)只将握手前、认证通过且身份匹配、带明确非零错误码的重置记为拒绝。握手后关闭仍允许独立回连。用公开实现解析请求并生成答复，4 种 MTU 各 27 组，均通过。 |

上述外部对照在独立测试工程中完成。Windows 对照采用上游编译出的协议程序集、`PeerGoProbe` 的请求与解析方法，以及 Mac 的 Release 核心库。其余报文包括断开、普通设备信息、端口请求和回复、三类应用打开、能力确认、RIL 初始化、激活与撤销、路由请求。同一输入只比较共有字段或确定性报文，不要求平台专用能力相同。上游两个 Windows 测试项目编译成功。上游完整版 PairedLink 在 Linux 运行到 Windows `crypt32.dll` 时停止，未算通过。本仓库保留的 Windows PairedLink 测试通过。OpenHarmony 对照固定到 [7aa1de0](https://github.com/openharmony/communication_dsoftbus/tree/7aa1de055a281d0a1279a6f76f3cf397e1ec9b4a)，编译所列收发、查表和消息处理函数。系统服务、链路环境、设备信息及批准行为由测试替身提供。商用手机端的共享服务不在公开代码内。

#### 相同模拟手机对照

下表以 1.0.10 和 1.0.11 的 Release 核心库运行同一组模拟手机脚本。每版 38 次，包含提前授权及延后约 4.8 秒的按需授权。模拟成功均须完成配置、路由确认、隔离网络验证及停止恢复。场景数量不能换算成真机成功率。

| 情况 | 每版次数 | 1.0.10 | 1.0.11 |
| --- | ---: | --- | --- |
| 认证收尾前请求端口或复用 | 6 | 未收到答复 | 6 次完成 |
| 用入组后的新地址请求同一直连组 | 8 | 未收到答复 | 8 次完成 |
| 使用预约地址或无初始状态后正常回连 | 10 | 10 次完成 | 10 次完成 |
| 握手前带匹配身份和明确错误码的重置 | 4 | 通道错误 | 均报告手机拒绝并保留错误码 |
| 身份不符、无错误码、零值或冲突的重置 | 8 | 通道错误 | 均停止，未记为授权或明确拒绝 |
| 握手后关闭且始终无回连 | 2 | 按时停止 | 按时停止。不会擅自改走另一个通道 |

**安装包复核**　另从两版 ZIP 的单文件程序中分别取出原始 ARM64 核心程序集。使用 QEMU 10.0.13 和 Linux ARM64 .NET 10.0.16，在断网回环环境运行同一组 38 次对照。每版 38 次的结果都符合上表，包括两次完整等待超时、一次连接仅发起一个应用请求和恢复后配对记录不变。此项直接执行包内的托管代码。macOS 原生框架、系统授权及手机端仍由测试替身提供。

**边界时序**　额外执行 48 次组主信息回应时序测试、36 次提前回连等待测试与 96 次双链路交叉邀请。手机提前索要端口或复用时，等待期内禁止先回复再验证。超过等待上限的请求不发布端口。测试中由模拟手机在完成验证后再次请求，Mac 未重新发起共享。两种链路交叉邀请分别覆盖原预约地址、实际关联地址及两种到达顺序。

**诊断格式 11**　在格式 10 上增加 `Channel.InitialLifetimeMs`（初始握手成功至首次关闭的毫秒数，无法计算时为空）、`EndpointReuseAdvertised`（是否声明可复用端口）、`EarlyCallback`（未等待、等到就绪或等待到期）、`AssociatedClientSelected`（已验证的同组请求是否选择入组后不同的地址）。保留原有的 `ReusedEndpoint` 表示实际收到的复用标志。新字段不写入具体地址或端口。界面测试和诊断回放另核对 1,152 种状态组合。

### 1.0.10 的五轮回归

**适用范围**　初始请求得到有效的通道答复，随后在没有收到应用数据的情况下关闭。此时手机仍可独立建立信令通道。旧格式没有记录组主是否再次发起直连，因此无法从旧版的 `SignalTimeout` 确定具体原因。保留 30 秒的总等待期限和初始关闭后的 25 秒上限。没有收到手机确认时不会配置共享路由或报告联网。

| 轮次 | 复核对象 | 结果 |
| --- | --- | --- |
| 1 · 同组请求 | [组协商](Core/Session/PhoneGroup.cs)、[共享连接引用](../src/Transport/OwnedP2pLinkLease.cs) | 对已认证手机通过蓝牙或 Wi-Fi 发送的同组请求，核对身份、组配置、协商地址及当前监听状态后返回结果。不接受改组、替换地址或脱离当前监听器的请求。重复请求只保留一次引用，常规复用单独计数。 |
| 2 · 消息顺序 | [直连控制通道](../src/Transport/P2pAuthenticatedChannel.cs)、[共享生命周期](../src/Transport/PairedSharingSession.cs) | 在直连握手后、交换业务端口前，用同一条 Wi-Fi 控制连接查询手机接口，最多等 1.2 秒。缺少可选答复仍可继续。测试复现了迟到的不匹配答复不能中止另一条通道等待的问题。修复后，正在等 TCP 和蓝牙初始答复的两项测试均在 3 秒内停止并回滚。 |
| 3 · 超时和恢复 | [隔离联调](Tests/Integration.cs)、[模拟手机](Tests/CallbackPhone.cs) | 覆盖授权提前或按需、先关闭后回连、旧地址后收到正确请求、接口信息迟到、接口变化、缺少地址和取消。另用真实定时器核对拒绝、无回连、无网络配置与路由确认超时。 |
| 4 · 提示和隐私 | [只读检查](Core/Platform/InboundPolicy.cs)、[测试](Tests/InboundPolicyTests.cs)、[界面](UiTests/Program.cs) | 回连超时且未收到入站连接才在清理后查询系统防火墙及本应用规则。命令替身覆盖阻止所有入站、限制应用、未设限制、未知输出、失败和取消。明确限制或接口变化会暂停自动重连。重复消息不会冲掉有效记录。 |
| 5 · 兼容性与交付 | [原生接口](Native)、[构建与包校验](Build) | 校对 95 个 Objective-C 选择器、13 个原生方法、1 个回调和 Wi-Fi 结构布局。另行构建 Windows 的 PairedLink 和 ConnectionChecks，运行 PairedLink。对照两份干净构建和安装包内的程序集，解压复核可执行文件、签名页、资源和使用指南。 |

**新旧版对照**　在隔离回环网络里用相同的模拟手机代码分别调用 1.0.9 和 1.0.10 的 Release 核心库。蓝牙场景使用按需授权，模拟等待约 4.8 秒，收到初始答复后再等 480 毫秒发送关闭。Wi-Fi 场景用提前授权，初始答复后等 740 毫秒关闭。下表描述的是测试输入，不代表特定手机发过这些消息。

| 初始通道关闭后模拟手机的行为 | 1.0.9 | 1.0.10 |
| --- | --- | --- |
| 用蓝牙重新请求同一组，再申请回连端口 | 未收到同组答复，回连超时 | 两种发起方式均完成批准、模拟联网与恢复 |
| 用 Wi-Fi 重新请求同一组，再申请回连端口 | 控制通道停止 | 两种发起方式均完成批准、模拟联网与恢复 |
| 直接回连，或延迟 24 秒再回连 | 均能完成 | 均能完成，缺少可选接口应答也可连接 |
| 不发送任何后续请求 | 回连超时并恢复 | 回连超时并恢复，不更改配对 |

**公开实现交叉检查**　按 OpenHarmony 7.0 的[组主请求](https://github.com/openharmony/communication_dsoftbus/blob/7aa1de055a281d0a1279a6f76f3cf397e1ec9b4a/core/connection/wifi_direct_cpp/processor/p2p_v1_processor.cpp#L1370-L1399)、[已有成员处理](https://github.com/openharmony/communication_dsoftbus/blob/7aa1de055a281d0a1279a6f76f3cf397e1ec9b4a/core/connection/wifi_direct_cpp/processor/p2p_v1_processor.cpp#L933-L966)和[接口与协商答复](https://github.com/openharmony/communication_dsoftbus/blob/7aa1de055a281d0a1279a6f76f3cf397e1ec9b4a/core/connection/wifi_direct_cpp/processor/p2p_v1_processor.cpp#L1016-L1048)，在临时测试目录单独编译上述处理逻辑、[协商消息](https://github.com/openharmony/communication_dsoftbus/blob/7aa1de055a281d0a1279a6f76f3cf397e1ec9b4a/core/connection/wifi_direct_cpp/data/negotiate_message.cpp#L162-L213)和 [JSON 编解码器](https://github.com/openharmony/communication_dsoftbus/blob/7aa1de055a281d0a1279a6f76f3cf397e1ec9b4a/core/connection/wifi_direct_cpp/protocol/json_protocol.cpp)。以模拟对象提供接口、组、通道和引用状态。用这段 C++ 代码读取客户端的接口查询、生成接口答复和同组请求，读回客户端结果。两种发起方式和两种同组请求路径共四种组合全部通过。六个标准结果字段相符，另带的 `KEY_GC_IP` 与 `KEY_IP` 一致，用于[等候握手时更新地址](https://github.com/openharmony/communication_dsoftbus/blob/7aa1de055a281d0a1279a6f76f3cf397e1ec9b4a/core/connection/wifi_direct_cpp/processor/p2p_v1_processor.cpp#L1564-L1587)。这些测试没有运行手机系统服务，也没有使用真实设备数据。

**诊断格式 10**　保留格式 9 的字段，`Channel` 另有以下五项。只导出枚举值或布尔值。信息不足时不会推断是防火墙、VPN 或个人热点导致超时。

| 字段 | 含义 |
| --- | --- |
| `Owner` | `None`、`Waiting`、`Confirmed`、`NoAddress`、`NoReply` 或 `Changed`。分别表示未查、正在等待、地址相符、信息不完整、超出查询时间、接口信息不符。迟到的答复可以更新状态。 |
| `GroupRequest` | `None`、`Bluetooth`、`Wifi` 或 `Both`。记录通过检查的同组请求路径，不能证明手机已收到结果。 |
| `GroupMismatch` | 是否曾有不符合本组条件的请求。后续有效请求仍能处理。 |
| `WifiMacChanged` | 加入临时网络前后的网卡地址是否不同。不会修改系统的私有地址设置。 |
| `Firewall` | `Unchecked` 未查、`Unknown` 无法判断、`Off` 系统防火墙关闭、`BlockAll` 限制所有非必要入站、`AppBlocked` 限制本应用、`NoBlockReported` 已识别的规则未报告阻止。无法验证其他网络过滤器和实际数据包的去向。 |

### 1.0.9 的五轮回归

**故障范围**　如果 `Step=Signal`、`InitialClosed=true`、`InitialDataReceived=false`，并且没有端口复用、回连或拒绝记录，初始应用通道曾经通过校验，随后在未交付应用数据时关闭。这个现象不能确定防火墙是否拦截了回连，也不能说明手机已经拒绝授权。用静态地址、提前授权和两端分别通过身份验证的场景，在初始请求确认约 650 毫秒后关闭通道，复现了约 26 秒后退出的行为。

| 轮次 | 检查内容 | 结果 |
| --- | --- | --- |
| 1 · 本机路径 | [临时地址生效后的首次 TCP 连接](Core/Network/Station.cs) | 原有 18 秒预算内，只有主机或网络不可达才会分别等待 200、450、850 毫秒后换新套接字。重试前复核接入点、地址和手机路由。[地址测试](Tests/AddressTests.cs)验证中途取消、地址失效、换网、隧道接管和路由消失都停止。系统明确拒绝和服务拒绝不会重试 |
| 2 · 发起方式 | [单次蓝牙请求](../src/Transport/BrProxyInitial.cs)和[共享会话](../src/Transport/PairedSharingSession.cs) | Wi-Fi 发起仍为默认。提前完成两条链路身份验证及端口交换，选定一种方式发出初始请求。蓝牙和 Wi-Fi 均可接收独立回连。不并发发起，不会在一次尝试中换方式重发 |
| 3 · 回包先后顺序 | [蓝牙模拟端](Tests/BluetoothInitial.cs)和[隔离联调](Tests/Integration.cs) | 提前到达的请求只有初始答复校验通过后才处理。活动通道的重复确认须一致。初始通道释放后，迟到确认曾导致 `DataChannel`，现已忽略且不复用旧编号。对端身份错误、手机拒绝和用户取消均停止。静默关闭后仍可回连，始终静默则超时并恢复 |
| 4 · 操作与诊断 | [确认页](App/MainWindow.cs)、[诊断](Core/Session/ChannelProgress.cs)和[界面测试](UiTests/Program.cs) | “用蓝牙发起共享”仅对这次手动操作有效。无数据关闭后回连超时才建议改用蓝牙。确认前可取消或改回。以无网且自动连接开启的配置，复现手动蓝牙启动失败后 3 秒触发默认重试。现已暂停该重试，手动重启共享即可恢复。已建立链路后的掉线保持原策略 |
| 5 · 兼容与交付 | 公开消息实现、真实等待时间、重复测试和 ARM64 包 | 比较测试与发布程序中的托管方法，解压复验版本、权限、资源、指南与签名。编译 Windows 的 PairedLink 和 ConnectionChecks，并在回环网络中运行 PairedLink。未运行 Windows 桌面应用 |

**公开实现对照**　上游 [SessionProbe 发起普通蓝牙字节会话](https://github.com/flypigJ/commshare/blob/5bb2746f5bf7fa8924cd1d3c3e5f9a7dc5f56561/src/Transport/SessionProbe.cs#L296-L302)及[验证答复](https://github.com/flypigJ/commshare/blob/5bb2746f5bf7fa8924cd1d3c3e5f9a7dc5f56561/src/Transport/SessionProbe.cs#L417-L425)给出了独立发起的消息格式。这里沿用该格式和已配对连接，保留真实设备验证及手机同意的要求。Windows 桌面流程仍可沿用原本的 TCP 发起方式。

在临时测试环境单独编译 OpenHarmony 7.0 的[通用字段和普通握手解析](https://github.com/openharmony/communication_dsoftbus/blob/7aa1de055a281d0a1279a6f76f3cf397e1ec9b4a/core/transmission/trans_channel/proxy/src/softbus_proxychannel_message.c#L1655-L1802)及[答复生成函数](https://github.com/openharmony/communication_dsoftbus/blob/7aa1de055a281d0a1279a6f76f3cf397e1ec9b4a/core/transmission/trans_channel/proxy/src/softbus_proxychannel_message.c#L1430-L1479)。测试替身负责本地设备信息、加密封装和运行环境，使用临时身份与基础字节会话。将 Mac 请求的消息体交给公开 C 函数解析并生成正常答复，再验证成功、拒绝、身份不符和重复答复等分支。对端 MTU 为 2,048、4,096、65,535、1,048,576 字节时各通过 13 项。此项补充对照没有运行完整的手机系统或厂商服务，不计入上述 307 项。

**诊断格式 9**　保留格式 8 的字段。`Channel.Initial` 记录选择的发起方式 `Wifi` 或 `Bluetooth`。是否已发出或得到答复还要看 `Step`。`BluetoothAdvertised` 只记录蓝牙控制器是否提供可用于声明回连能力的本机地址，隐藏地址时仍可通过已认证的连接发送请求。`BluetoothInner` 只记录是否收到身份匹配的系统内部通道请求，应用不会接管该通道。以上字段均不包含真实地址。`Refusal=BluetoothOpen` 区分蓝牙开通拒绝与移动数据拒绝。到手机的连接还可记录 `Route.State=HostUnreachable` 或 `NetworkUnreachable`，与明确的系统拒绝分开。

**真机边界**　此版本需要手机支持相应的共享请求及回连。若手机只允许特定平台、角色或其他认证条件，应用会停止。实际蓝牙、CoreWLAN、钥匙串、系统权限、蜂窝数据和商用 HarmonyOS 7 的行为尚未在真机上验证。

### 1.0.8 的五轮回归

**问题范围**　`OpenChannel → Signal` 表明蓝牙和 Wi-Fi 身份验证、端口交换、首个 TCP 连接及服务打开答复均已通过。此时手机尚未通过信令通道完成移动数据协商。初始通道正常关闭后，手机仍能另行回连。仅有 `SignalTimeout` 和 `InitialClosed` 不能证明手机拒绝、防火墙拦截或 VPN 分流。

| 轮次 | 检查内容 | 改动与验收 |
| --- | --- | --- |
| 1 · 回连能力 | 旧版的蓝牙节点只说明蓝牙能力。稍后更新的直连节点可能不会进入手机选路时的设备记录 | [共享认证](Core/Protocol/IndependentAuthentication.cs)使用经本机确认的 Wi-Fi 接口，提前声明直连、IP 和端口复用。只验证配对时不声明。对照结果见下表 |
| 2 · 接口和角色 | 设备记录和建组协商使用不同的角色编号。启用私有地址后，当前网卡地址也可能变化 | [节点信息](../src/Transport/LocalP2pServiceProfile.cs)区分尚未入组和已加入，使用同一协商标识。对端可以通过已认证的蓝牙或 Wi-Fi 再次查询当前直连接口。换网、失去地址、接口名或对端不符时不返回地址 |
| 3 · 初始数据 | 没有状态消息也能回连。截断帧曾被当成正常关闭，已在缓冲区的端口请求可能早于事件订阅 | [通道测试](Tests/ChannelTests.cs)依次截断测试包的每个位置，核对完整包、正常关闭和异常中断。先注册进度，再处理控制通道。可识别手机主动复用首次交换的端口 |
| 4 · 授权与界面 | 在加入临时 Wi-Fi 后等待密码会占用手机的建组时间 | [确认页](App/MainWindow.cs)以“先授权再连接”为主操作，保留“按需授权连接”。必须由用户选择，自动连接不申请管理员权限。蓝牙连接期间切网会在发送旧地址前停止。[界面测试](UiTests/Program.cs)核对三类回连超时、导出字段和重试入口 |
| 5 · 复查与交付 | 不同回包时机、延迟批准、拒绝、取消与恢复，以及共用代码的兼容性 | 复跑真实计时和隔离联调，检查 ARM64 应用与测试的托管方法、压缩包内容和权限。另为 Windows 编译 PairedLink 与 ConnectionChecks，并在回环网络运行 PairedLink。未运行 Windows 桌面程序 |

**新旧版对照**　在独立回环网络中，模拟手机保存蓝牙阶段实际收到并验证的节点信息。用 OpenHarmony 7.0 Release 源码中的 `P2pStaticCommCapa`、`P2pDynamicCommCapa`、`P2pReuseFeatureCheck` 及其读取逻辑检查该记录。本机能力与设备记录读取接口使用测试替身，未运行整个手机系统。旧版与新版均开启压缩，蓝牙阶段请求证书，直连阶段不请求。模拟手机在初始服务打开后约 740 毫秒结束发送，不发送初始成功或拒绝状态，也不发起第二次端口查询。未通过选路检查时不回连，通过后使用第一次交换的端口。

| 模拟场景 | 1.0.7（8ec663e） | 1.0.8 |
| --- | --- | --- |
| 读取蓝牙节点，手机支持 P2P 和复用 | 静态和动态 P2P 位均未设置，无复用标记 | 两项 P2P 能力、IP 和复用均可用 |
| 静态地址，连接中等待管理员确认约 4.2 秒，普通直连回连 | `SignalTimeout`，约 25.8 秒 | 信令、数据、网络验证和恢复均完成 |
| 提前授权，复用端口并使用配对蓝牙认证上下文建立 TCP 回连 | `SignalTimeout`，约 25.8 秒 | 两个 TCP 通道均通过校验，完成共享和恢复 |

超时时间从交换端口起算。测试使用真实 TCP 套接字，蓝牙、系统设置、移动网络和上网结果由测试替身提供。两版都保留原配对。测试可以复现这类超时，无法据此断定商用 HarmonyOS 7 采用了相同选路逻辑。没有延长原先 30 秒总等待和初始通道关闭后最多 25 秒的限制。没有自动重发授权请求，也没有放宽手机身份、回连请求或移动数据批准的校验。

[集成测试](Tests/Integration.cs)与[模拟手机](Tests/CallbackPhone.cs)内置以上选路条件的等价断言，普通离线测试不依赖其他仓库。另覆盖系统不提供本机蓝牙地址、请求端口前重查接口、初始帧不完整、没有状态的正常关闭和有数据但没有可识别状态的关闭。

**公开实现依据**　以下链接均固定到 OpenHarmony 7.0 Release 的 `7aa1de0`。

- [认证完成通知](https://github.com/openharmony/communication_dsoftbus/blob/7aa1de055a281d0a1279a6f76f3cf397e1ec9b4a/core/authentication/src/auth_device.c#L351-L374)对普通 P2P 认证提前返回。[选择路径](https://github.com/openharmony/communication_dsoftbus/blob/7aa1de055a281d0a1279a6f76f3cf397e1ec9b4a/core/bus_center/lnn/lane_hub/lane_manager/src/lnn_select_rule.c#L523-L545)分别检查[静态及动态 P2P 能力](https://github.com/openharmony/communication_dsoftbus/blob/7aa1de055a281d0a1279a6f76f3cf397e1ec9b4a/core/bus_center/lnn/lane_hub/lane_manager/src/lnn_lane_communication_capability.c#L169-L220)和[复用特性](https://github.com/openharmony/communication_dsoftbus/blob/7aa1de055a281d0a1279a6f76f3cf397e1ec9b4a/core/bus_center/lnn/lane_hub/lane_manager/src/lnn_select_rule.c#L230-L249)。
- [两组角色常量](https://github.com/openharmony/communication_dsoftbus/blob/7aa1de055a281d0a1279a6f76f3cf397e1ec9b4a/interfaces/kits/connect/wifi_direct_types_struct.h#L46-L63)、[空闲时同步接口](https://github.com/openharmony/communication_dsoftbus/blob/7aa1de055a281d0a1279a6f76f3cf397e1ec9b4a/core/connection/wifi_direct_cpp/entity/p2p_entity.cpp#L381-L387)和[连接成功后的同步](https://github.com/openharmony/communication_dsoftbus/blob/7aa1de055a281d0a1279a6f76f3cf397e1ec9b4a/core/connection/wifi_direct_cpp/processor/p2p_v1_processor.cpp#L1671-L1701)对应设备记录的 `P2P_ROLE` 从 0 变为 8。V1 建组请求仍然使用 `KEY_ROLE=5` 和 `KEY_EXPECTED_ROLE=3`。
- [查询直连接口的答复](https://github.com/openharmony/communication_dsoftbus/blob/7aa1de055a281d0a1279a6f76f3cf397e1ec9b4a/core/connection/wifi_direct_cpp/processor/p2p_v1_processor.cpp#L1016-L1030)包含协商地址和组内 IP。[交换端口](https://github.com/openharmony/communication_dsoftbus/blob/7aa1de055a281d0a1279a6f76f3cf397e1ec9b4a/core/transmission/trans_channel/tcp_direct/src/trans_tcp_direct_p2p.c#L888-L933)后可[复用端口](https://github.com/openharmony/communication_dsoftbus/blob/7aa1de055a281d0a1279a6f76f3cf397e1ec9b4a/core/bus_center/lnn/lane_hub/lane_manager/src/lnn_lane_link.c#L1527-L1550)，并使用[既有蓝牙认证上下文](https://github.com/openharmony/communication_dsoftbus/blob/7aa1de055a281d0a1279a6f76f3cf397e1ec9b4a/core/transmission/trans_channel/tcp_direct/src/trans_tcp_direct_wifi.c#L134-L144)。

**诊断格式 8**　[Channel](Core/Session/ChannelProgress.cs) 保留格式 7 字段，增加两个布尔值。`InitialDataReceived` 仅表示已经收到完整且通过验证的初始应用数据。它和 `InitialAccepted` 可能不同。`ReusedEndpoint` 表示已经校验并应答的请求中出现端口复用标记。`Reuse` 仍表示主动请求复用直连组的路径。端口复用时 `Reuse` 和 `Endpoint` 都可能是 `None`。不会导出端口、地址或消息内容。

### 1.0.7 的五轮回归

以 1.0.6（`5fee023`）为起点。每轮先在改动前运行新增用例，观察失败，再使用同一输入验证修复。下表中的现象来自测试环境，无法单凭旧截图判断真机遇到了哪一种。

| 轮次 | 复现的行为 | 修复后的检查 |
| --- | --- | --- |
| 1 · 手机回连 | 初始答复还没验证就收到信令，或开始激活后才收到初始拒绝。数据通道也可能比批准稍早到达 | 先验证初始答复。明确拒绝立即终止并保留返回码。仅在请求已发出、正在等批准时给数据通道最多 1.2 秒，收到批准才接纳。覆盖蓝牙和 Wi-Fi 两种信令路径 |
| 2 · 蓝牙业务通道 | 重复握手会干扰现有会话。蓝牙数据先到时，如果阻塞读取，同一连接后续的批准也无法抵达 | 只对已核对的同一请求重复确认，不创建第二个处理器。保留至多一个待确认的蓝牙数据请求，继续读取信令。核对拒绝、过期和重试 |
| 3 · 地址、DNS 与恢复 | 路由查询或系统授权期间，地址、接入点、默认出口或 DHCP 提供的 DNS 已变化。原先的清理可能误删后来添加的配置 | 在申请授权前、授权后都先逐个核对 DNS 路由，再读默认出口和当前 DNS。保留新 DNS，核对地址掩码与路由作用域。无法确认归属时保留配置，允许重试恢复。见[切换测试](Tests/HandoffTests.cs)和[清理测试](Tests/TemporaryChangeTests.cs) |
| 4 · 窗口与停止 | 隐藏设置、诊断或确认窗口后，自动连接可能不再运行。保存设置失败又可能取消手动暂停。直连中断还会丢失最后一步 | 覆盖实际启动等待、隐藏和重新打开窗口、手动停止、保存或忘记失败。记录最后通道阶段，依据拒绝来源显示原因 |
| 5 · 蓝牙首包 | RFCOMM 数据可能早于打开通知或有效的 MTU，回调返回后原缓冲区也可能被改写 | 立即复制，待核对手机、通道和 MTU 后按顺序交付。暂存上限为 64 包、1,048,600 字节。取消、通道不符和溢出时丢弃暂存数据。用拆成三段的首帧验证跨语言交付 |

成功用例检查移动数据停用、直连组释放、原网络恢复和配对记录保留。拒绝、取消和超时用例核对停止原因及清理结果。蓝牙、系统网络设置和手机都有测试替身，TCP、UDP、TLS、超时计时器和生产状态机在隔离环境中实际运行。

压力复跑中曾出现一次路由授权事件缺少已收到配置的标记。双端回归用例在解析完配置后、通知完成前暂停控制线程，同时启动数据通道。旧代码会提前读到配置，现统一等控制线程发出通知。回归同时检查两条路径在路由授权时都已标明收到配置。

### 1.0.5 在打开共享通道时显示 MobileTimeout

1.0.5 的“正在打开共享通道”出现在已配对蓝牙认证、Wi-Fi 关联、地址确认和直连认证完成后。此时尚不能确定手机是否已经回连。初始连接结束后等待 5 秒、正常等待 12 秒以及启动过程等待 60 秒都可能出现同一提示。只有该阶段的旧截图时，无法定位到单个原因。

**新旧版对照**　在隔离回环网络里编译两个版本，使用相同的模拟手机和内核 TCP 套接字。两版均从应用内保存的测试配对开始。测试覆盖启动直到停止和释放。模拟手机使用测试身份，联网验证由替身返回。

| 模拟手机行为 | 1.0.5（31ee7b0） | 1.0.6 |
| --- | --- | --- |
| 静态地址，手机正常立即回连 | 通过 | 通过 |
| 手机通过已认证的蓝牙请求直连复用和回连端口 | 2 秒内未收到复用答复 | 正确答复并完成共享 |
| Wi-Fi 复用，Mac 加入后使用另一个私有地址 | 答复标识与建组时不同 | 匹配建组标识，继续核对实际网卡和地址 |
| 初始连接结束，6.5 秒后回连 | `OpenChannel → MobileTimeout` | 通过 |
| 初始连接保持打开，13 秒后回连 | `OpenChannel → MobileTimeout` | 通过 |

**协议依据**　以下公开源码用于互操作参考，商用 HarmonyOS 7 的行为仍需实际设备确认。

- OpenHarmony 7.0 的[协商链路选择](https://github.com/openharmony/communication_dsoftbus/blob/7aa1de055a281d0a1279a6f76f3cf397e1ec9b4a/core/connection/wifi_direct_cpp/command/connect_command.cpp#L125-L155)和[复用请求](https://github.com/openharmony/communication_dsoftbus/blob/7aa1de055a281d0a1279a6f76f3cf397e1ec9b4a/core/connection/wifi_direct_cpp/processor/p2p_v1_processor.cpp#L1824-L1851)允许使用已经建立的蓝牙链路。[复用等待时间](https://github.com/openharmony/communication_dsoftbus/blob/7aa1de055a281d0a1279a6f76f3cf397e1ec9b4a/core/connection/wifi_direct_cpp/processor/p2p_v1_processor.h#L44-L48)为 2 秒。认证完成后立刻抵达的请求可等待监听端口登记，最多 1.2 秒。收到请求前仍只使用一个蓝牙读取者。
- [复用应答](https://github.com/openharmony/communication_dsoftbus/blob/7aa1de055a281d0a1279a6f76f3cf397e1ec9b4a/core/connection/wifi_direct_cpp/processor/p2p_v1_processor.cpp#L1050-L1079)与[按基地址查找链路](https://github.com/openharmony/communication_dsoftbus/blob/7aa1de055a281d0a1279a6f76f3cf397e1ec9b4a/core/connection/wifi_direct_cpp/data/link_manager.cpp#L104-L119)使用建组标识。[处理客户端握手](https://github.com/openharmony/communication_dsoftbus/blob/7aa1de055a281d0a1279a6f76f3cf397e1ec9b4a/core/connection/wifi_direct_cpp/processor/p2p_v1_processor.cpp#L1301-L1321)会采用 `KEY_GC_IP`。Mac 同时写入兼容字段 `KEY_IP`，二者均为当前网卡实际拥有的地址。
- [回连端口交换](https://github.com/openharmony/communication_dsoftbus/blob/7aa1de055a281d0a1279a6f76f3cf397e1ec9b4a/core/transmission/trans_channel/tcp_direct/src/trans_tcp_direct_p2p.c#L698-L740)允许使用已认证的备选连接。链路存续时才处理端口请求。对端和目标地址、当前关联与监听状态必须匹配，响应沿用请求序号和原认证链路。
- [V1 命令定义](https://github.com/openharmony/communication_dsoftbus/blob/7aa1de055a281d0a1279a6f76f3cf397e1ec9b4a/core/connection/wifi_direct_cpp/data/negotiate_message.h#L23-L37)与[断开处理](https://github.com/openharmony/communication_dsoftbus/blob/7aa1de055a281d0a1279a6f76f3cf397e1ec9b4a/core/connection/wifi_direct_cpp/processor/p2p_v1_processor.cpp#L1250-L1290)区分普通释放 `5` 与强制断开 `32`。两条控制链路共享同一份复用计数。一次普通释放仅归还一次复用，强制断开会结束整组。测试单独覆盖两个应用跨链路复用、立即回连、强制断开、蓝牙信令与 TCP 数据通道组合。

**真实时限**　[集成测试](Tests/Integration.cs)让模拟手机逐步停止应答，使用程序自身的时钟，不在测试代码中缩短等待时间。信令回连最多等待 30 秒。初始连接先关闭时最多再等 25 秒，仍受原 30 秒上限以及从开始交换端口起算的 60 秒启动上限约束。用户通道建立后，网络配置和路由确认分别使用独立的 45 秒、15 秒等待。

| 停止应答的位置 | 预期阶段 | 错误码 |
| --- | --- | --- |
| 端口交换 / 初始连接答复 | `Endpoint` / `InitialReply` | `ChannelOpenTimeout` |
| 初始连接先关闭 / 保持打开，均无回连 | `Signal` | `SignalTimeout` |
| 交换能力后不再发送初始化信息 | `Modem` | `MobileTimeout` |
| 手机已明确报告移动服务不可用 | `Availability` | `MobileUnavailable` |
| 已开通移动数据，未打开用户通道 | `User` | `UserTimeout` |
| 已打开用户通道，未提供配置 | `Configuration` | `MobileTimeout` |
| 发出路由请求后没有确认 | `Route` | `RouteTimeout` |

**1.0.7 的诊断格式 7**　[`Channel`](Core/Session/ChannelProgress.cs) 保留原有的 11 个字段，能区分拒绝来源时才增加 `Refusal`。旧版的 `Auth`、`Address` 和 `Route` 保留。诊断记录不包含端口、地址、会话名称、配置内容或协议原文。

| 字段 | 含义 |
| --- | --- |
| `Step`、`ElapsedMs` | 最近的共享步骤、从开始交换端口起经过的毫秒数 |
| `Reuse`、`Endpoint` | 收到复用和端口查询的路径，可能为 `None`、`Bluetooth`、`Wifi`、`Both` |
| `Incoming` | 收到对端 TCP 连接或观察到未支持的通道请求。收到连接本身不能证明信令已建立 |
| `Signal`、`User` | 实际接纳的信令、用户通道所走的链路 |
| `InitialAccepted`、`InitialClosed` | 是否收到初始成功状态，初始连接是否已结束 |
| `MobileReady`、`ConfigurationReceived` | 手机报告的移动数据可用性，未知为 `null`。是否收到网络配置与配置是否有效分别判断 |
| `Refusal`（可选） | `DirectOpen` 服务连接、`Initial` 初始请求、`Activation` 移动数据请求、`Route` 路由请求。迟到的拒绝可能对应更早的步骤 |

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
- 隔离会话通过 `MobileClient.ConnectAsync` 进入，使用手机模拟器返回的地址与动态端口。P2P 与 TCP Direct 使用真实 TCP 套接字。蓝牙复用和蓝牙信令使用帧传输替身以及实际应用编解码。移动网络状态检查由测试替身提供，不代表已经取得运营商出口。
- 另两项隔离测试分别启动本地 DNS 和 HTTPS 服务。HTTPS 使用一次性的 localhost 测试证书，只在隔离测试进程中信任测试 CA。验证正确域名通过、错误域名被拒绝、503 不能作为联网成功。系统信任库保持原样。
- 回滚测试在 POSIX shell 执行实际控制流程，使用测试函数替代系统网络命令，覆盖正常结束、终止信号、执行失败和外部网络更改。没有调用真实 Mac 的路由、定位或 Wi-Fi 服务。

## 复现

默认的 `bash Mac/Build/build.sh` 会跑核心与界面测试。Mac 上还会自动运行原生及跨语言蓝牙测试。测试均不依赖手机。第一次访问软件源后，可用 `--offline` 禁止远端还原。可在 Release 编译后单独运行。

```bash
dotnet Mac/Tests/bin/Release/net10.0/CommShare.Tests.dll
dotnet Mac/Tests/bin/Release/net10.0/CommShare.Tests.dll "Route /" "Address /" "Approval /" "Rollback /" "Group /" "Station /" "Channel /"
dotnet Mac/Tests/bin/Release/net10.0/CommShare.Tests.dll "Auth /" Pairing Trust
dotnet Mac/UiTests/bin/Release/net10.0/CommShare.UiTests.dll Mac/out/screens
CS_SANITIZE=1 bash Mac/Build/test-bluetooth.sh "$PWD/Mac/Tests/bin/Release/net10.0/CommShare.Tests.dll"
python3 -I Mac/Build/verify.py Mac/out/CommShare.app
```

在允许非特权用户创建独立网络命名空间且安装了 util-linux、iproute2 的 Linux 上，可运行 `bash Mac/Build/test-isolated.sh` 复现 84 项常规隔离测试。`CS_SLOW_APPROVAL_TEST=1` 增加 12 秒后批准以及两种延迟回连。`CS_SLOW_CHANNEL_TEST=1` 增加 14 项真实时限测试，顺序等待约 8 分钟。脚本只在新命名空间的回环接口配置临时地址，退出时一并释放。若要复现包含全部 364 项测试的断网构建，先准备好锁定依赖、.NET 10 SDK、Zig 0.14.1 以及 apple-codesign 0.29.0 的 `rcodesign`。可通过 `ZIG` 和 `RCODESIGN` 指定可执行文件路径。

Linux 上的蓝牙测试额外使用 Clang 19 和 [libobjc2 v2.3](https://github.com/gnustep/libobjc2/tree/v2.3)。将 `CS_OBJC_ROOT` 指向包含 `include/objc` 与 `lib/libobjc.so` 的安装目录，必要时设置 `CLANG`。未设置该目录的 Linux 构建会跳过 33 个原生及跨语言测试。Apple 平台使用系统 Objective-C 运行时和 Foundation。两种平台都将 [Bluetooth.m](Native/Bluetooth.m) 原样编译到单独的测试目标中，使用测试专用的蓝牙接口和可手动推进的队列。

```bash
export CS_LOCAL_PAIR_TEST=1 CS_ISOLATED_TEST=1 CS_SLOW_APPROVAL_TEST=1 CS_SLOW_CHANNEL_TEST=1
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
- [package.py](Build/package.py) 将运行时和托管组件发布为自包含 ARM64 程序，裁取各依赖的 ARM64 架构并进行本地临时签名。在构建掩码为 0077 时，签名工具新建的资源清单可能仅对构建用户可读。打包时会在签名后再次设置并核对 ZIP 中每个条目的权限。目录与程序为 0755，签名清单及其他普通文件为 0644。无测试组件、.NET SDK、开发者证书或私钥随包发布。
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
| LocalNetwork、TcpUnreachable、LinkAuthentication、DataChannel | Mac 入站和本地网络许可、实际无线网卡地址、手机二次认证和反向业务连接。 |
| ChannelOpenTimeout、SignalTimeout、SignalProfile | 核对 `Initial`、最后一步、初始数据及回连记录。若 Wi-Fi 初始通道无数据关闭且没有回连，可手动选用蓝牙发起。仅凭超时无法确定原因。 |
| MobileTimeout、MobileUnavailable、UserTimeout | 核对 `Channel.Step`、`MobileReady`、`Signal`、`User` 与配置到达状态。 |
| MobileDeclined、MobileConfiguration、RouteTimeout、RouteDenied | 手机能否使用移动数据、提供有效配置并接受当前源地址。 |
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
