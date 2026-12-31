# CommShare for Mac

[返回项目首页](../README.md) · [真机测试指南](GUIDE.txt) · [离线验证记录](VALIDATION.md)

在 Apple Silicon Mac 上，通过已配对的华为手机使用移动数据。此版本面向 **macOS 15 及以上、Mate 90 Pro Max、HarmonyOS 7**。应用自带 .NET 运行时，无需安装驱动或在手机端安装软件。

**1.0.3（构建 4）**　修复了配对码验证后，Mac 将部分可选证书请求直接判为 `AdditionalProof` 的问题。蓝牙重连和 Wi-Fi 直连使用相同的身份校验规则，支持协商 gzip 压缩。仍需手机接受普通独立配对。Mac 不提供华为硬件证书，手机拒绝时会终止连接。

**从 1.0.2 升级**　从菜单栏退出旧版，解压替换整个应用。点“诊断”，确认顶部显示 1.0.3。无需删除系统蓝牙配对。上次如果在“正在重新连接并确认身份”失败，本机没有保存那次配对，请点“系统已配对设备”，选中手机后重新完成应用内配对。已经配对过的手机可直接开始共享。

**验证范围**　1.0.3 在 Linux 上完成交叉构建、离线联调和新旧版对照。实机反馈显示旧版在重连认证时停止，具体触发条件无法从旧版提示单独确定。新版能否通过手机认证、加入临时直连组和使用移动数据仍需真机验证。

<img src="Images/home.png" width="540" alt="CommShare for Mac 首次连接界面，来自离线界面测试">

## 安装与连接

1. 解压 `CommShare-Mac-1.0.3-arm64.zip`，将整个 `CommShare.app` 拖入“应用程序”。下载仓库的源码 ZIP 只包含源码，需要按下方步骤构建。
2. 这份测试包使用本地临时签名，未经 Apple 公证。若 macOS 阻止打开，请先核对来源与校验值。确认可信后可在“系统设置 → 隐私与安全性”中选择“仍要打开”。[Apple 的相关说明](https://support.apple.com/zh-cn/102445)
3. 手机开启蓝牙、WLAN、移动数据和“通信共享”，关闭个人热点。解锁并打开手机的蓝牙设置页。Mac 开启蓝牙和 Wi-Fi。
4. 点“搜索附近手机”。若手机已在 Mac 的“系统设置 → 蓝牙”中配对，可直接点“系统已配对设备”。选中手机后点“开始配对”，核对两端提示，在 Mac 中输入手机显示的六位应用配对码。应用重新连接验证身份后才会保存配对。
5. 点“开始共享 → 连接手机”。Mac 会暂时离开原 Wi-Fi。允许必要的系统权限，等面板显示“正在使用手机网络”后打开新网页验证。
6. 点“停止共享”检查原 Wi-Fi 是否恢复。关闭窗口会保留菜单栏图标，退出应用会结束会话。配对后，可在设置中开启“无网时自动连接”和“登录后自动打开”。

完整的首次验收、网络恢复和故障处理步骤见 [GUIDE.txt](GUIDE.txt)。压缩包内也有相同的中文指南。

## 权限与数据

| 项目 | 使用方式 |
| --- | --- |
| 蓝牙 | 搜索附近设备，通过 IOBluetooth 的 SDP 和 RFCOMM 与选中手机配对、认证并协商直连。 |
| 定位服务 | macOS 用这一权限保护 Wi-Fi 标识。CoreWLAN 需要读取网络名称和接入点地址。应用不请求经纬度。 |
| 本地网络及入站连接 | 与手机在临时网络内双向通信。业务端口绑定本机协商地址，并验证已配对对端。 |
| 登录钥匙串 | 保存这一台手机的配对记录和必要的网络恢复记录。配对码不写入文件。设置中可“忘记手机”。 |
| 临时管理员授权 | 优先使用 DHCP。仅手动连接可按需添加协商地址、缺失的默认网关或临时 DNS。不会替换其他网卡的默认路由。 |
| 联网检查 | 核对系统默认 IPv4 出口与源地址，通过 DNS 和 HTTPS 检查百度、Apple、Microsoft 中的两个站点。正常时约 120 秒一次，失败后约 30 秒一次。 |

“已连接，上网尚未验证”表示手机链路已建立，尚未通过上网检查。可重新验证。若现有 DNS 解析失败且手机提供了不同的可用服务器，可手动选择“临时使用手机 DNS”。应用仅写入当前会话专属的动态配置。停止、失败或退出时，按 DNS、网关、地址的顺序释放本次更改，再尝试恢复原 Wi-Fi。

“诊断”保留本次运行最近 96 条阶段记录。手动导出时生成 JSON，不会自动上传。格式 3 中 `paired` 表示已保存应用配对记录，`selectedSystemPaired` 表示所选设备在列表中是否标为系统已配对，未选择时为 `null`。`NativeCode` 记录可用的 macOS 返回码，`Result` 保留给手机协议返回码。

认证事件的 `Auth` 对象只包含链路、步骤、协议版本、是否请求附带证书、对端压缩能力和收到的设备信息是否压缩。字段名与数值含义见[离线验证记录](VALIDATION.md)。文件还包含系统版本、CPU 架构、自动连接开关和时间。不含设备名、设备标识、账号及其哈希、地址、SSID、协议原文、配对码或密钥。

## 与 Windows 版的差异

- 本版请求手机担任 Wi-Fi Direct 组主机（GO），Mac 通过 CoreWLAN 作为普通无线客户端加入。支持协商的 2.4 GHz / 5 GHz、WPA2 Personal 和同一私有 IPv4 /24 网段。手机若只允许原生 Wi-Fi Direct 成员，应用会停止并给出错误。
- 当前 Wi-Fi 会临时断开。自动连接默认关闭，只在未关联无线网络且没有 IPv4 出口时尝试。手动点停止会暂停本次运行的自动连接。这里不提供 Windows 版的双链路待命和无缝切换。
- 使用手机确认的独立配对。未接入 HMS 同账号登录。系统控制入口为 Mac 菜单栏，无需 Win+A 扩展、Npcap、Wintun 或 Windows 服务。
- 上网验证范围为默认 IPv4 连接，不能证明所有应用、IPv6 或代理流量都走手机。

## 从源码构建

在仓库根目录执行。请保留同一级的 `src/` 和 `notices/`。Mac 端需要 Apple Silicon、macOS 15 或以上、Xcode 命令行工具及对应 SDK、[.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) 和 Python 3.9 或以上。验证时使用的 SDK 为 10.0.405。

```bash
bash Mac/Build/build.sh
```

首次从源码构建会按锁文件还原 NuGet 包。依赖已经缓存时，可禁用远端源重新构建。

```bash
bash Mac/Build/build.sh --offline
```

脚本依次执行锁定还原、Release 编译、测试、ARM64 自包含发布、原生库编译、临时签名和完整性校验。Mac 上用系统 SDK、Clang 和 codesign，自动执行蓝牙生命周期测试、跨语言回调测试和不访问蓝牙或钥匙串的本机自检。产物位于 `Mac/out/`，包含应用、ZIP、SHA-256 文件和界面测试截图。

可在 Mac 上单独核验安装包。以下命令以下载文件夹中同时有 ZIP 和对应校验文件为例。

```bash
cd ~/Downloads
shasum -a 256 -c CommShare-Mac-1.0.3-arm64.zip.sha256
codesign --verify --deep --strict --verbose=2 /Applications/CommShare.app
/Applications/CommShare.app/Contents/MacOS/CommShareMac --self-check
```

Linux 交叉编译、额外联调、文件结构和实测边界见 [VALIDATION.md](VALIDATION.md)。

## 来源

本移植基于 [flypigJ/commshare](https://github.com/flypigJ/commshare) 的 v1.0 协议代码以及本仓库的 [4906834](https://github.com/MrCashmere/Huapple_Connect/commit/4906834406aadac195937849d564a86b079ae90c)。协议、加密和共享业务中可跨平台的文件由 [Core/CommShare.Core.csproj](Core/CommShare.Core.csproj) 直接引用，平台适配位于本目录。保留 Windows 版与构建工具。共享的身份消息和设备信息编码新增可选压缩参数，Windows 版调用仍使用原默认值。

第三方声明见 [Notices](Notices) 和 [Bouncy Castle 许可](../notices/BouncyCastle-LICENSE.md)，随应用一并分发。本项目与华为、Apple 均无隶属关系。
