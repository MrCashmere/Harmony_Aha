# CommShare · 手机通信共享

简体中文 | [English](README.en.md)

CommShare 是一款面向 Windows x64 的实验性托盘应用。它通过蓝牙发现和认证兼容的华为手机，通过 Wi-Fi 直连传输 IPv4 流量。普通 Wi-Fi 在线时，手机可以保持连接并待命。项目独立开发，与华为无官方隶属关系。

## 从源码构建

准备 Windows x64、PowerShell 7、.NET 10 SDK 和 [Wintun 0.14.1](https://www.wintun.net/) 官方压缩包。将压缩包解压至仓库外，使用其中的 AMD64 版 DLL。在仓库根目录执行以下命令，将示例路径改为实际路径。

```powershell
.\Publish.ps1 -WintunDll 'C:\deps\wintun\bin\amd64\wintun.dll' -NoSymbols
.\out\CommShare-win-x64\CommShare.exe
```

脚本校验 Wintun 的 SHA-256，生成自包含程序。请保留整个输出目录。再次构建时用 `-OutputDirectory` 指定新目录。标准构建从托盘操作，不含 Win+A 磁贴扩展。运行前请单独安装 [Npcap](https://npcap.com/)，确保电脑支持蓝牙和 Wi-Fi Direct。

## 首次连接

1. 打开电脑和手机的蓝牙、Wi-Fi，以及手机的移动数据和通信共享。建立连接和检查网络可能消耗手机流量。
2. 启动 CommShare，使用当前 Windows 账号确认管理员授权。共享引擎需要管理临时网卡、路由和防火墙规则。授权取消后可在托盘点击「准备共享」。
3. 打开手机蓝牙设置，在电脑通知区域找到移动网络图标。选中手机，点击「配对」，在手机上确认并按提示输入六位配对码。
4. 点击「开始共享」。需要立即使用手机流量时，点击「移动数据」。选择「恢复自动」可重新优先使用可联网的 Wi-Fi。结束时点击「停止共享」或退出托盘。

安装兼容的 HMS Core 并登录同一华为账号后，可优先发现同账号手机。普通蓝牙配对仍可独立使用。托盘菜单中的「同账号自动连接」默认开启，「登录后自动连接」默认关闭。手动停止会暂停自动重连。

## 排障

| 现象 | 如何检查 |
| --- | --- |
| 已连接但仍走 Wi-Fi | 自动模式下这是正常待命。选择「移动数据」，查看高亮线路并实际打开网页。VPN、代理和 IPv6 可能走其他路径。 |
| 找不到手机或直连忙 | 保持 Wi-Fi 开关开启，结束占用直连的投屏、热点或文件传输，再打开手机蓝牙设置重试。 |
| 手机拒绝共享 | 核对手机的移动数据、WLAN 和通信共享权限。只有身份验证失败时才需要尝试「重新配对」。 |
| 托盘没有图标 | 查看隐藏图标。程序只允许一个实例，重复启动不会打开新窗口。 |

## 隐私与开发

配对记录位于 `%LOCALAPPDATA%\CommShare`，配对密钥由当前用户的 Windows DPAPI 保护。共享引擎及会话报告位于 `%ProgramFiles%\CommShare`。设备发现与配对会使用设备名称和标识。请勿上传这些目录、账号令牌、配对码或原始抓包。报告问题时仅提供脱敏的错误类型、失败阶段和系统版本。

桌面界面在 `src/Desktop`，共享生命周期在 `src/Engine`，网络转发与选路在 `src/RawIp`。可在仓库根目录运行离线网络测试。

```powershell
dotnet run --project tests/RawIp/CommShare.Checks.csproj -c Release
```

机型、固件和网卡驱动会影响兼容性。测试通过不保证真机能上网。第三方许可与图标来源见 [notices](notices/)。本仓库未附带 Npcap、Wintun 或华为 SDK 二进制文件。再分发前请核实组件和图标授权。
