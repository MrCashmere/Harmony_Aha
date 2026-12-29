# CommShare · 手机通信共享

简体中文 | [English](README.en.md)

CommShare 是一款面向 Windows x64 的实验性托盘应用。它通过蓝牙发现和认证兼容的华为手机，通过 Wi-Fi 直连传输 IPv4 流量。普通 Wi-Fi 在线时，手机可以保持连接并待命。项目独立开发，与华为无官方隶属关系。

## 下载并运行

**[下载 CommShare.exe](https://github.com/flypigJ/commshare/releases/latest/download/CommShare.exe)** · [版本说明与 SHA-256](https://github.com/flypigJ/commshare/releases/latest)

适用于 Windows 10 2004 及以上版本的 x64 电脑，需要蓝牙和 Wi-Fi Direct。只下载上面的 EXE，双击即打开通信共享面板。程序已包含 .NET 10 和 Wintun，无需解压或安装 SDK。首次启动会将运行文件校验并缓存到 `%LOCALAPPDATA%\CommShare\runtime`，不会在 EXE 旁边生成文件。

共享网络需要 [Npcap](https://npcap.com/#download)。已安装时直接使用。缺少时可点击「安装 Npcap」，确认后程序从官网下载并校验安装包，再打开官方安装向导。也可自行到官网安装。完成后返回面板即可继续。请确认符合 [Npcap 许可](https://github.com/nmap/npcap/blob/master/LICENSE)。

升级时先从托盘退出旧版，再打开新 EXE。保留原有配对。若开启了登录自启，请固定 EXE 的存放位置，路径变化后在托盘菜单重新开启。

## 首次连接

1. 打开电脑和手机的蓝牙、Wi-Fi，以及手机的移动数据和通信共享。建立连接和检查网络可能消耗手机流量。
2. 打开手机蓝牙设置，在电脑面板中选中手机，点击「配对」。在手机上确认并按提示输入六位配对码。
3. 点击「开始共享」，用当前 Windows 账号确认管理员授权。共享引擎需要管理临时网卡、路由和防火墙规则。已有配对时，程序可能在启动时请求授权。取消后可以重新点击「开始共享」。
4. 需要立即使用手机流量时，点击「移动数据」。选择「恢复自动」可重新优先使用可联网的 Wi-Fi。结束时点击「停止共享」或退出托盘。

安装兼容的 HMS Core 并登录同一华为账号后，可优先发现同账号手机。普通蓝牙配对仍可独立使用。托盘菜单中的「同账号自动连接」默认开启，「登录后自动连接」默认关闭。手动停止会暂停自动重连。

## 排障

| 现象 | 如何检查 |
| --- | --- |
| 已连接但仍走 Wi-Fi | 自动模式下这是正常待命。选择「移动数据」，查看高亮线路并实际打开网页。VPN、代理和 IPv6 可能走其他路径。 |
| 找不到手机或直连忙 | 保持 Wi-Fi 开关开启，结束占用直连的投屏、热点或文件传输，再打开手机蓝牙设置重试。 |
| 手机拒绝共享 | 核对手机的移动数据、WLAN 和通信共享权限。只有身份验证失败时才需要尝试「重新配对」。 |
| 找不到面板 | 再次双击 EXE 可唤回已运行的面板，也可在托盘隐藏图标中找到信号图标。 |
| 无法下载或校验 Npcap | 到 [Npcap 官网](https://npcap.com/#download)下载安装，完成后重新打开面板。 |

## 从源码构建

准备 Windows x64、PowerShell 7.4+、.NET 10 SDK 和 [Wintun 0.14.1](https://www.wintun.net/) 官方压缩包。将压缩包解压至仓库外，在仓库根目录运行以下命令，替换 AMD64 版 DLL 的路径。

```powershell
.\Publish-SingleFile.ps1 -WintunDll 'C:\deps\wintun\bin\amd64\wintun.dll'
.\tests\SingleFile.ps1 -Exe .\out\single-file\CommShare.exe
```

打包脚本校验 Wintun，调用 `Publish.ps1` 生成自包含目录，再用 Windows 自带的 .NET Framework 4.x 编译器生成单文件。再次构建请用 `-OutputDirectory` 指定新目录。单文件版仅提供托盘入口，不包含 Win+A 扩展。打包检查会使用临时缓存，不会连接手机。

## 隐私与开发

配对记录位于 `%LOCALAPPDATA%\CommShare`，配对密钥由当前用户的 Windows DPAPI 保护。共享引擎及会话报告位于 `%ProgramFiles%\CommShare`。设备发现与配对会使用设备名称和标识。请勿上传这些目录、账号令牌、配对码或原始抓包。报告问题时仅提供脱敏的错误类型、失败阶段和系统版本。

桌面界面在 `src/Desktop`，共享生命周期在 `src/Engine`，网络转发与选路在 `src/RawIp`。可在仓库根目录运行离线网络测试。

```powershell
dotnet run --project tests/RawIp/CommShare.Checks.csproj -c Release
```

机型、固件和网卡驱动会影响兼容性。测试通过不保证真机能上网。第三方许可与图标来源见 [notices](notices/)。本仓库未附带 Npcap、Wintun 或华为 SDK 二进制文件。再分发前请核实组件和图标授权。
