<h1 align="center">
  <img src="https://raw.githubusercontent.com/flypigJ/commshare/main/src/Desktop/Assets/Firmware/communicationshare.png" width="60" alt=""><br>
  Aha
</h1>

<p align="center">在 Mac、Windows 或 Android（实验版）上使用华为手机的移动数据，无需开启个人热点。</p>

## Aha for Mac · 「Harmony」

**Apple Silicon · macOS 15 及以上**　[安装与构建](Mac/README.md) · [使用指南](Mac/GUIDE.txt) · [协议与验证](Mac/VALIDATION.md)

Aha 让 Mac 通过支持通信共享的华为手机使用移动数据。手机开启 WLAN、蓝牙、移动数据和通信共享，个人热点保持关闭。已配对时，点击“开始共享”，保留“用蓝牙发起共享”，选择“先授权再连接”。停止共享后，应用撤销本次网络改动并尝试恢复原 Wi-Fi。

**1.0.12** 默认先通过蓝牙与手机协商授权，由手机发起数据通道的建组协商。Aha 核对 Wi-Fi 身份与实际 IPv4 出口。系统域名解析失败时，可经单独授权临时使用手机提供的 DNS。旧版 CommShare for Mac 用户可以继续使用原配对。

## Aha for Android · 实验版

**Android 10 及以上 · arm64-v8a / x86_64**　[接收端与模块](Android/README.md) · [移植分析](Android/docs/PORTING.md) · [构建与验收](Android/docs/TESTING.md)

华为手机提供移动数据，Android 手机或平板运行接收端 APK 和 Magisk 或 KernelSU 辅助模块。首次配对需手动确认授权码，共享期间占用本地 VPN。当前提供实验源码，尚未完成华为真机端到端互通或两种管理器的真机安装验证。请勿将仓库源码 ZIP 当作模块安装。

[新增代码许可范围](LICENSING.md) · [MIT + No Capture 1.1](LICENSE)。下方保留原始 Windows 版的使用说明与下载链接。

## Windows 版

<p align="center">
  <a href="https://github.com/flypigJ/commshare/releases/latest/download/CommShare.exe"><img src="https://raw.githubusercontent.com/flypigJ/commshare/main/docs/images/download.svg" alt="下载 CommShare.exe（Windows x64）" width="202" height="44"></a><br>
  <sub>Windows x64
  · <a href="https://github.com/flypigJ/commshare/releases/latest">版本说明</a>
  · <a href="README.en.md">English</a></sub>
</p>

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="https://raw.githubusercontent.com/flypigJ/commshare/main/docs/images/panel-dark.png">
    <img src="https://raw.githubusercontent.com/flypigJ/commshare/main/docs/images/panel-light.png" width="268" hspace="8" vspace="4" alt="托盘面板已选中移动数据，电脑正通过手机上网">
  </picture>
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="https://raw.githubusercontent.com/flypigJ/commshare/main/docs/images/quick-settings-dark.png">
    <img src="https://raw.githubusercontent.com/flypigJ/commshare/main/docs/images/quick-settings-light.png" width="246" hspace="8" vspace="4" alt="Win+A 移动数据设置">
  </picture>
</p>

## 第一次连接

手机需运行鸿蒙 5 或更高版本。电脑需支持蓝牙和 Wi-Fi 直连，并运行 x64 版 Windows 10（2004 及以上）或 Windows 11。

1. 解锁手机，保持蓝牙、Wi-Fi、移动数据和通信共享开启，停留在蓝牙设置页。
2. 打开电脑蓝牙，双击 `CommShare.exe`，确认管理员授权。
3. 在电脑上选中手机，点 **开始配对**。在手机上确认后，在电脑上输入六位授权码，点 **确认配对**。
4. 点 **开始共享**。如果提示缺少 Npcap，选 **下载并安装**，安装完成后会自动继续连接。

> 下载 [Npcap](https://npcap.com/#download) 需要联网，建议在 Wi-Fi 环境下完成首次连接。

## 切换网络

手机名称下方显示电脑当前使用的网络，勾号表示你选择的模式。看到 **电脑使用 Wi-Fi** 时，手机已连接，正在待命。

| 面板选项 | 什么时候用 |
| --- | --- |
| **自动切换**（默认） | 优先用 Wi-Fi。Wi-Fi 无法上网时尝试切到手机，恢复后自动切回。 |
| **Wi-Fi** | 继续用已连接的 Wi-Fi。 |
| **移动数据** | 立即通过手机上网。状态会变为[电脑使用移动数据](https://raw.githubusercontent.com/flypigJ/commshare/main/docs/images/mobile-data.png)。 |

用手机流量时，需保持两端的 Wi-Fi 开启。

要断开连接，右键单击托盘图标，选择 **打开通信共享**，再点 **停止共享**。

## 电脑重启后自动连接

配对后，右键单击托盘图标，开启 **登录后自动连接**。重启电脑并登录 Windows 后，确认管理员授权，CommShare 会尝试连接上次配对的手机。

- 如果只想在无网时连接手机，开启 **无网时连接已配对手机**。此时，登录开关显示为 **登录后自动启动**。开盖、唤醒或断网时，CommShare 会先等 Windows 重连 Wi-Fi。
- 无网模式和 **同账号自动连接** 只能选一个。
- 手动点 **停止共享** 或 **取消连接** 会暂停本次运行中的自动连接。点 **开始共享** 可恢复。

自动连接成功或自动切到手机上网时，Windows 会发出通知。

## 在 Win+A 控制中心内管理 CommShare

首次配对和驱动安装需在 CommShare 中完成。按 <kbd>Win</kbd> + <kbd>A</kbd> 打开快速设置。在支持的系统上，**移动数据** 磁贴默认排在第一行第三格，长按即可拖动。磁贴变蓝时，电脑正在用手机流量。

- 点左侧图标使用手机流量。再点一次会切回可用的 Wi-Fi，手机转为待命。若 Wi-Fi 不可用，共享会停止。
- 点右侧箭头查看手机和本次流量，或切换上网方式。要断开连接，点 **停止共享**。

<details>
<summary>哪些系统支持磁贴？如何只用托盘？</summary>

磁贴使用随包附带的 Windhawk 1.7.3 扩展。目前仅在系统文件匹配的 Windows 11 x64 版本 `26320.10022`、`26320.10137` 和 `26320.10270` 上尝试启用。首次加载可能需要下载微软的调试符号。

系统版本不匹配、其他 Windhawk 实例正在运行或扩展加载失败时，仍可使用托盘。退出 CommShare 会卸载磁贴。若只想用托盘，启动前将环境变量 `COMMSHARE_NO_TILE` 设为 `1`。

</details>

---

[反馈问题](https://github.com/flypigJ/commshare/issues) · [从源码构建](https://github.com/flypigJ/commshare/blob/main/docs/BUILD.md)

CommShare 是独立开发的实验性项目，与华为公司无隶属关系。
