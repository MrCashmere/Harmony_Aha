# 从源码构建 CommShare

[返回首页](../README.md) · [English](BUILD.en.md)

## 构建单文件版

在 Windows x64 上安装 [PowerShell 7.4 或更高版本](https://github.com/PowerShell/PowerShell/releases) 和 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)。下载 [Wintun 0.14.1](https://www.wintun.net/builds/wintun-0.14.1.zip)，解压到仓库外。下例假设解压目录为 `C:\deps`。

在仓库根目录打开 PowerShell 7，运行以下命令。

```powershell
$wintun = 'C:\deps\wintun\bin\amd64\wintun.dll'
.\Publish-SingleFile.ps1 -WintunDll $wintun
```

输出文件为 `out\single-file\CommShare.exe`。脚本会核对 DLL 的 SHA-256，只接受官方压缩包里的 AMD64 版本。再次构建时，用 `-OutputDirectory .\out\build-2` 指定新目录，避免覆盖上一次的结果。

[Publish-SingleFile.ps1](../Publish-SingleFile.ps1) 先调用 [Publish.ps1](../Publish.ps1) 生成自包含目录，再用 Windows 自带的 .NET Framework 编译器把目录和校验清单嵌入[启动程序](../src/Launcher/Program.cs)。托盘和 Win+A 旁的移动数据卡片都编译在桌面程序里，无需额外安装外壳扩展。

调试时可以直接生成目录版。保留整个 `out\CommShare-win-x64` 目录，从里面启动 `CommShare.exe`。

```powershell
.\Publish.ps1 -WintunDll $wintun
```

## 测试

```powershell
.\tests\SingleFile.ps1 -Exe .\out\single-file\CommShare.exe
dotnet run --project tests/RawIp/CommShare.Checks.csproj -c Release
dotnet run --project tests/Connection/ConnectionChecks.csproj -c Release
dotnet run --project tests/Popup/PopupChecks.csproj -c Release -- --check-startup
dotnet run --project tests/Popup/PopupChecks.csproj -c Release -- --check-wake
dotnet run --project tests/Popup/PopupChecks.csproj -c Release -- --check-quick .\out\quick-preview
```

第一条命令在临时目录检查打包结果、缓存修复和重复启动。接着分别检查网络转发与选路、连接状态与重连逻辑。`--check-startup` 模拟授权通过、取消和失败，检查面板与托盘的启动时机。`--check-wake` 向隐藏窗口发送模拟开合盖消息，使用模拟网络和共享引擎。验证手机流量是否可用仍需[连接真机](../README.md#第一次连接)。

`--check-quick` 在模拟会话里检查位置、拖动、切网和流量计数，保存原生窗口截图。已展开 Windows 11 快速设置时，可用 `--check-quick-live` 检查真实面板旁的停靠与焦点，手机状态和操作仍由测试程序模拟。

## 源码目录

| 目录 | 用途 |
| --- | --- |
| [Desktop](../src/Desktop/) | 托盘菜单、通信共享面板、自动连接 |
| [Pairing](../src/Pairing/) 和 [Identity](../src/Identity/) | 蓝牙配对和本地设备身份 |
| [HmsDiscovery](../src/account/HmsDiscovery/) | 同账号设备发现 |
| [Engine](../src/Engine/) | 建立和结束共享会话 |
| [RawIp](../src/RawIp/) | IPv4 转发和网络选择 |

仓库不附带 Npcap、Wintun 或华为 SDK 二进制文件。发布包中包含 Wintun，用户另行安装 [Npcap](https://npcap.com/#download)。再分发前请查阅[第三方许可](../notices/)和[图标来源](../notices/Signal-icons.txt)。
