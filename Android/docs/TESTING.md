# 构建与验证手册

## 构建

从 Harmony_Aha 根目录执行 `cd Android`，下文的相对路径均以此为起点。请保留仓库根目录的 `LICENSE` 和 `LICENSING.md`。没有真机或 root 也可以完成构建与主机测试。文中的实测记录来自迁入前的原型，仓库集成后的构建与回归尚未完成。

| 工具 | 本次使用的环境 |
| --- | --- |
| 主机 | Linux x86-64、Bash、Git、Python 3、OpenSSL、GNU coreutils、GCC |
| 托管层 | .NET SDK 10.0.405，Android 工作负载 36.1.2，BouncyCastle.Cryptography 2.6.2 |
| Android | JDK 21，SDK Platform 36，Build Tools 36.0.0，NDK r28c（28.2.13676358） |
| 转发器 | Go 1.27.5，gVisor 提交 `cd110d9dec04`，其余版本由 `Forwarder/go.mod`、`go.sum` 固定 |
| 可选设备测试 | Android SDK Platform Tools，AOSP x86_64 API 29 / 35 的一次性可调试模拟器 |

先安装工具链。在所用 SDK 下执行 `dotnet workload install android`，确认 `dotnet workload list` 和 `dotnet --version`。准备好 Android SDK 命令行工具及已接受的本地 SDK 许可。下面是使用 SDK Manager 标准目录的例子。

```bash
export ANDROID_HOME="$HOME/Android/Sdk"
export JAVA_HOME="/path/to/jdk-21"
export PATH="$JAVA_HOME/bin:$ANDROID_HOME/cmdline-tools/latest/bin:$ANDROID_HOME/platform-tools:$PATH"
sdkmanager "platform-tools" "platforms;android-36" "build-tools;36.0.0" "ndk;28.2.13676358"
export ANDROID_NDK_HOME="$ANDROID_HOME/ndk/28.2.13676358"
bash tools/build.sh
```

- `python3 tools/module.py` 只打包模块。ZIP 根目录包含 `module.prop`、`customize.sh`、`action.sh`、`lease.sh`、`skip_mount`、`LICENSE` 和 `LICENSING.md`。只支持管理器安装。文件模式和归档时间固定，允许重复验证。
- `python3 tools/reference.py` 优先使用显式指定的 `COMMSHARE_UPSTREAM=/path/to/commshare`，该仓库必须包含 `4906834406aadac195937849d564a86b079ae90c`。未指定时先读取 Harmony_Aha 本地历史，缺少对象时才使用 `.work/upstream/` 并按需从上游取回。脚本从 Git 对象读取白名单文件，不运行上游构建脚本。按该版本行号选择 PIN / GO 配置，不能只替换提交号升级。
- `.work/reference/` 中 47 个协议源文件仅供本地编译，另生成上游 PairedLink 合成测试。Android 保留交互式配对和已配对认证，替换 Windows 身份存储、用户输入、蓝牙和接口逻辑。原项目内未发现项目级开源许可，分发前应确认权利。
- `tools/native.sh` 为两个 ABI 构建 `libcommroute.so`。`tools/notices.py` 收集许可证。`tools/sign.sh` 用 `.work/sign/` 的本地随机密钥签名，首次构建会生成新密钥。保管好该目录，不把它发给其他人。不同密钥不能覆盖安装。卸载旧 APK 会丢失本地配对。
- `tools/check_build.py` 检查合并后的清单、VPN 服务权限、Java 回调及 APK 中的 DEX、ABI、原生库内容、ELF 页面对齐和许可文件。另用 `apksigner verify`、`zipalign -c -P 16 4` 和 `aapt dump badging` 验证签名、对齐和元数据。静态对齐通过仍需在 16 KB 页设备做运行测试。
- 结果写入 `out/`。执行 `(cd out && sha256sum --check SHA256SUMS.txt)`。Android APK 使用本地自签名测试证书，构建工具与签名会影响文件 SHA-256。不要假定两次自建 APK 会逐字节相同。

## 分层测试

```bash
# 主机测试。模块使用隔离的 ip 模拟程序，不修改主机网络
python3 Tests/test_module.py
python3 tools/reference.py
dotnet restore Tests/Checks.csproj --locked-mode
dotnet run --project Tests/Checks.csproj -c Release --no-restore

# Go 转发与本机回环测试，需要可用的本地套接字
(cd Forwarder && go mod verify && go vet ./... && go test -race -count=5 -timeout=120s .)
```

1. 上游 PairedLink 合成对端与 `Tests/Lab.cs`、`Tests/Modem.cs` 覆盖已配对认证、错误密钥与过期绑定拒绝、单读取器、分片、超时、乱序确认、拒绝入组、授权码一次性输入、加密存储、RIL 请求与返回值、数据令牌、`5502` 地址和停用清理。测试使用合成材料。没有模拟出一台完整的鸿蒙手机。
2. `Tests/test_module.py` 使用隔离命令记录器和管理器函数替身。8 组检查覆盖安装条件、输入验证、规则冲突、部分写入失败、并发互斥、正常结束、输入中断、心跳超时、信号和停用。管理器函数替身只能检查脚本约定。
3. `Forwarder/engine_test.go` 通过两个用户态协议栈和成对文件描述符模拟 TUN。验证 73,728 字节 TCP 半关闭回显、5 个大小不同的 UDP 数据报、流重用、无效包过滤以及活动连接退出。`probe_test.go` 只使用本地 DNS 和临时测试证书，校验成功、私网回答拒绝、TCP 失败和不受信证书拒绝四种结果。
4. `DeviceLab/` 是独立包名的测试应用，原生测试库只将指定测试地址转到本机回环。它和测试服务器均不打入接收端。只在空白的 x86_64 AOSP 模拟器安装。设备上的旧系统可能首先出现系统蓝牙或位置权限提示。

## 模拟器复跑

以下步骤仅用于自己创建的可调试 AOSP 模拟器。不要在真实手机上运行模拟器测试脚本。所有 ADB 命令明确指定模拟器序列号。`adb root` 使用 AOSP 调试镜像的正式功能，并不提供 Magisk 或 KernelSU 的任何安装或授权验证。

```bash
serial=emulator-5554
adb -s "$serial" install -r out/CommShare-Receiver-0.1.0-lab.apk
adb -s "$serial" shell am start -n dev.commshare.receiver/.MainActivity
# 点击“离线自检”。下列操作只用于一次性 AOSP 调试镜像
adb -s "$serial" root
adb -s "$serial" wait-for-device
adb -s "$serial" push Module/. /data/local/tmp/csr-module/
adb -s "$serial" push Tests/android_lease.sh Tests/android_go.sh /data/local/tmp/
adb -s "$serial" shell sh /data/local/tmp/csr-module/action.sh
adb -s "$serial" shell sh /data/local/tmp/android_lease.sh

# 交叉编译并在 Android 本机执行 Go 测试
(
  cd Forwarder
  export GOOS=android GOARCH=amd64 CGO_ENABLED=1
  export CC="$ANDROID_NDK_HOME/toolchains/llvm/prebuilt/linux-x86_64/bin/x86_64-linux-android29-clang"
  go test -c -mod=readonly -trimpath -ldflags="-s -w -extldflags=-Wl,-z,max-page-size=16384" -o ../.work/forwarder.test .
)
adb -s "$serial" push .work/forwarder.test /data/local/tmp/
adb -s "$serial" shell 'chmod 0700 /data/local/tmp/forwarder.test && /data/local/tmp/forwarder.test -test.v -test.timeout 180s'

# 编译独立测试应用，使用本机 SDK 的测试签名
bash tools/device_lab.sh
adb -s "$serial" install -r DeviceLab/bin/Release/net10.0-android36.0/android-x64/dev.commshare.devicelab-Signed.apk
adb -s "$serial" shell am start -n dev.commshare.devicelab/.MainActivity
```

- 先点测试应用里的 **测试 VPN 回环**，确认本地系统 VPN 授权。该 VPN 只接收 `dev.commshare.devicelab` 自身到 `198.51.100.18/32` 的流量。实际 TUN 经过 `Forwarder/engine.go`，最后一跳改为 `127.0.0.1`。验证 TCP 8,192 字节、UDP 32 / 1,180 / 41 字节及 VPN 退出。可用 `adb -s "$serial" shell ip -o link show` 对比测试前后接口，确认应用仍在前台而 TUN 已消失。
- 保持 Wi-Fi 开关开启，点 **测试 Wi-Fi Direct 建组**。按系统版本允许附近设备或使用期间定位。测试使用生产代码 `App/GroupOwner.cs`，在实际组主地址上绑定两个不同端口并验证组信息。勾选保持选项时，等待出现 `GO ready for shell test` 后运行 `adb -s "$serial" shell sh /data/local/tmp/android_go.sh`，结束后点 **释放直连组**。测试只执行 `LINK / PING / END`，不会把未认证设备当作网关。
- 用 `adb -s "$serial" shell logcat -d -s CommShareLab:I` 查看测试应用的固定结果。模拟器测试结束后卸载测试应用并删除一次性模拟器。

## 本次实测记录

固定版本为 `0.1.0-lab`。2026-12-31 在 Linux 主机和两台独立的 AOSP x86_64 调试模拟器上执行。设备系统保持 SELinux Enforcing。下表中的通过指对应部件完成表内检查。

| 测试项目 | Android 10 / API 29 | Android 15 / API 35 | 证据边界 |
| --- | --- | --- | --- |
| 接收端安装、冷启动和离线自检 | 通过 | 通过 | 使用实际 APK，包含 Keystore 临时密钥、协议加密和原生库。自检不连接华为手机 |
| 缺少管理器时的本机检查 | 按预期退出 | 按预期退出 | 正式接收端显示 `module`，随后确认无残留前台服务、临时路由、直连组或 TUN。Android 15 还复测了拒绝可选通知权限的分支 |
| 独立测试应用的系统 VPN | 通过 | 通过 | 只测试自身 UID、单地址路由，经过系统 TUN 和实际转发引擎。TCP、UDP 回显和退出后的接口列表均核对过 |
| Wi-Fi Direct 2.4 GHz 临时建组 | 通过 | 通过 | 通过公开 API 建组、绑定两个监听端口、读取组信息及释放。模拟器无真实无线射频条件 |
| 模块与隔离虚拟网卡 | 通过 | 通过 | 使用接收端实际 UID 和系统 `ip`，走完 `LINK → VIA → PING → END`。验证其他 UID 和未绑定源地址不会匹配，确认规则与专用表已撤销 |
| 设备上的转发器测试 | 6 组通过 | 6 组通过 | 直接在 Android 上执行交叉编译的测试，包括本地 DNS / TLS 正反例。访问验证站点的实际蜂窝出口待测 |
| 双应用隔离链路 | 通过 | 通过 | 不同 UID 的普通测试应用 → 系统 VPN → 接收端原生转发代码 → 专用路由 → veth → 无外网的独立网络命名空间。对端确认来源为组主模拟地址，客户端核对实际回显。步骤见文末 |

主机的协议测试、模块 8 组测试、依赖完整性和 Go 静态分析通过。转发器启用竞争检测后重复 5 次通过。APK 的 arm64-v8a 和 x86_64 对应 ELF 加载段均至少按 16 KiB 对齐，未实测 ARM64 设备。测试没有安装 Magisk、KernelSU、厂商 ROM 或真实 SIM。

### 复测发现

- Android 的 mksh 启动外部工具时会关闭部分文件描述符。模块以 `flock -n 0 <&9` 把锁文件复制到该子命令的标准输入，父进程仍用原有输入收指令。
- .NET for Android 36.1.2 增量构建时遇到过 Java 回调无法解析。构建改用显式 JNI 注册和非增量生成，并检查 DEX 回调与真实启动。
- 在无硬件加速的 Android 10 模拟器上，负载较高时 `am start -W` 曾先报等待超时。随后同一进程正常显示界面，离线自检通过，缺少模块时按预期退出。未用这个环境评估真机启动耗时。
- 单纯释放 .NET 的 Java 对象引用，曾让系统里的 `tun0` 留到进程退出。现显式关闭 `ParcelFileDescriptor`，再释放托管对象。两台模拟器复测时测试进程仍存活，系统 TUN 均已消失。
- Android 15 可能在 `Channel.Close()` 返回后才调用 `OnChannelDisconnected`。通道监听器现在单独保留连接状态，由系统释放。删除直连组后再读取组状态，避免把“操作已受理”当成“组已经消失”。
- Android 10 模拟器曾在重复建组时报告 `BUSY (2)`，服务日志显示底层 supplicant 初始化直连接口失败。遇到此情况不会强拆现有组或自动操作系统 Wi-Fi 开关。确认没有活动直连组后，在模拟器中手动重开 Wi-Fi 恢复。
- 最后一次直连组与脚本联合测试中，两套系统均返回 `PASS real GO link validation, scoped rule, heartbeat and rollback` 和 `PASS / GO, listeners, release`。退出后，两台模拟器的各自应用进程均维持原 PID，没有残留组地址或 `17557` 规则。没有尝试邀请未经认证的设备。

## 真机验收

建议先用空闲备用机。共享方保持移动数据、通信共享、蓝牙和 Wi-Fi 开启。接收端关闭自己的蜂窝数据、断开有互联网的普通 Wi-Fi 和以太网，保持 Wi-Fi 无线电开启。避免系统自动回连或 VPN 断开后切回本机流量造成误判。不要把真实 PIN、私钥、MAC、SSID、直连口令或配对文件写入测试记录。

| 阶段 | 通过条件 | 失败时先看 |
| --- | --- | --- |
| 离线自检 | 界面提示“离线自检通过”，不发起 root 或系统 VPN 授权 | `offline-crypto`、`offline-keystore`、`offline-native`。核对构建、系统及 CPU 架构 |
| 模块与本机检查 | 通过当前管理器安装、重启，模块操作键能识别接收端。应用主动申请 root，创建和释放本次专用组 | `module`、`module-uid-rule`、`module-conflict`、`wfd-busy`、`wfd-create`。检查管理器授权、附近设备权限、当前直连任务和频段 |
| 用户确认配对 | 两端系统配对，手机确认通信共享，本机输入本次的六位授权码后出现配对记录 | `rfcomm`、`br-auth`。核对蓝牙服务和两端信任记录。按需两端解除后重新配对 |
| 验证通路 | 手机作为 GC 加入，直连认证通过，收到可用的移动数据配置和 `5502` 回执。DNS 及 TLS 均通过，随后自动断开 | `join-timeout`、`p2p-auth`、`data-call`、`phone-route`、`module-neighbor`、`module-policy`、`dns`、`tcp`、`tls`。按出现顺序排查。单一域名也可能因当地网络策略不可达 |
| 其他应用联网 | 建立 VpnService 后用其他应用打开未缓存 HTTPS 资源。观察接收端上下行计数和共享方移动数据增量。再检查 UDP、锁屏、连续传输和恢复 | `vpn`、`tun`、`forwarder`。核对其他 VPN、私人 DNS、系统后台限制和目标应用是否允许使用计费网络 |
| 停止、断链、重连 | 先用通知停止，再分开测试手机关闭通信共享、用户撤销 VPN、接收端正常重启。每次确认接口和规则已撤销 | `group-cleanup`、`module-cleanup`、`tun-cleanup`。检查系统连接状态，清理失败时重启。不要清空系统路由表 |

建议分别记录 Magisk 和 KernelSU 的版本、接收端 ROM 与内核、两端设备和系统版本、使用频段、失败阶段及数值码。若需对比成功率，每种组合至少单独记录冷启动、第二次连接和主动断开三种结果。只有两端真实设备、另一个应用成功用到移动数据且退出正常，才能把该组合列为端到端通过。

### 只读核对路由

在自己的接收端终端里可以核对以下信息。授权终端应用 root 也会扩大权限范围，仅在确有需要且信任该终端时使用。输出只在本机查看。

```sh
su -c 'ip -4 rule show'
su -c 'ip -4 route show table 63537'
ip -o link show
```

先记录操作前的基线。建组后规则优先级 `17557` 应只匹配接收端 UID 及当前 GO 的 `/32` 地址。手机同意并通过邻居核验后，表 `63537` 才应包含指向手机直连 IPv4 的默认项。停止后回到基线。未创建的表可能提示不存在。模块对其他程序预先占用的资源会直接报冲突。

回退时先在应用停止共享，必要时删除本机配对和手机端信任记录。然后撤销应用的 root 与 VPN 权限，卸载 APK，通过管理器卸载模块并重启。若曾中止 root 子进程，重启可清除暂存的内核路由。模块不写开机脚本。

## 可选的双应用隔离测试

此实验用于回答一个单看 `ip route get` 无法回答的问题。由普通 Android 应用发出的数据，能否经过 VPN、转发器和受限路由，真正到达独立下一跳并返回。测试端是仅提供固定回显的本地进程，不实现华为协议。**请只在本次实验专用的空白 AOSP x86_64 可调试模拟器运行。不要在有个人数据的设备执行。** 要求模拟器内核支持 veth 和网络命名空间，系统提供 `unshare -n`。不修改 SELinux 模式，不写开机配置。

- `PathClient` 使用独立应用 UID，只在默认网络为本实验的 VPN，且目标路由为精确的 `198.51.100.18/32` 时执行。它仅收发确定性测试字节，完全不需要 root。
- `DeviceLab` 的测试模式只把上述客户应用到该单一地址的流量送入 TUN，调用与接收端相同的 Go `CSStart`、`CSStats` 和 `CSStop` 入口，不做回环地址替换。测试应用的源地址固定为 `192.168.251.1`，接口索引由测试脚本传入。
- 模块安装目录和接收端 APK 保持原样。脚本在私有临时目录复制 `lease.sh`，只把允许的包名替换为 `dev.commshare.devicelab`。模拟器内的 `192.168.251.2` 与 `198.51.100.18` 均位于隔离命名空间中，该空间没有默认路由。服务端分别核对源地址、TCP 数据内容、UDP 三次长度和来源端口。
- 该实验只覆盖转发和路由。普通应用的全局 VPN 路由、Android 厂商网络限制、华为手机真实回程与公网访问仍须单独验收。

沿用前文 `serial` 和模块推送步骤，先完成一次单应用回环，结束后保持系统无其他 VPN。

```bash
bash tools/device_lab.sh
bash tools/path_lab.sh
adb -s "$serial" install -r DeviceLab/bin/Release/net10.0-android36.0/android-x64/dev.commshare.devicelab-Signed.apk
adb -s "$serial" install -r .work/path/PathClient.apk
adb -s "$serial" push .work/path/isolated-peer Tests/android_path.sh /data/local/tmp/
adb -s "$serial" shell 'chmod 0700 /data/local/tmp/isolated-peer && sh /data/local/tmp/android_path.sh'
# 等待“测试隔离路径”按钮出现，点击并按系统要求批准测试 VPN。脚本自动拉起客户应用
adb -s "$serial" shell logcat -d -s CommSharePath:I CommShareLab:I
```

只有当本次 `CommSharePath` 记录 `PASS isolated TCP 8192 and UDP 32/1180/41`、隔离端记录 `PASS peer TCP and UDP from GO source`、脚本正常退出并确认接口和规则消失时，才判为通过。若脚本退出时结果不完整，检查本次对应 PID 的日志，完成后丢弃该测试镜像。

### 本次双应用实测

| 模拟系统 | TUN 读取字节 | TUN 写回字节 | 客户应用逐字节校验 | 隔离端检查来源 | 脚本退出后 |
| --- | ---: | ---: | --- | --- | --- |
| Android 10 | 10,525 | 10,317 | 通过 | 通过 | 无本次规则、TUN 或 veth |
| Android 15 | 10,421 | 10,161 | 通过 | 通过 | 无本次规则、TUN 或 veth |

计数取转发器停止前最后一次输出，包含 IP 包头、TCP 确认等开销，和载荷字节数不同。每次数据方向的应用层载荷相同，共 9,445 字节。该小样本不用于估算真实带宽或流量计费。以下是两套镜像均得到的关键结果，省略时间、进程标识与其他系统日志。

```text
PASS real GO link validation, scoped rule, heartbeat and rollback
PASS / GO, listeners, release
PASS / Android TUN, TCP, UDP, release
PASS scoped route, negative lookups and rollback
PASS isolated TCP 8192 and UDP 32/1180/41
PASS peer TCP and UDP from GO source
path_exit=0
no-rule
no-lab-interfaces
```
