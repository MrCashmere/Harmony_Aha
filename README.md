# CommShare

在 Windows 上用华为手机的移动数据上网，不用开个人热点。

**[下载 CommShare.exe](https://github.com/flypigJ/commshare/releases/latest/download/CommShare.exe)**（Windows x64） · [版本说明](https://github.com/flypigJ/commshare/releases/latest) · [常见问题](https://github.com/flypigJ/commshare/blob/main/docs/FAQ.md) · [English](README.en.md)

<p>
  <img src="https://raw.githubusercontent.com/flypigJ/commshare/main/docs/images/wifi.png" width="316" alt="通信共享面板，当前使用 Wi-Fi">
  <img src="https://raw.githubusercontent.com/flypigJ/commshare/main/docs/images/mobile-data.png" width="316" alt="切换到移动数据后的面板，右下角可恢复自动选择">
</p>

## 第一次连接

手机要支持「通信共享」。电脑需运行 x64 版 Windows 10（2004 及以上）或 Windows 11，并支持蓝牙和 Wi-Fi 直连（Wi-Fi Direct）。

1. 打开两台设备的蓝牙和 Wi-Fi。在手机上开启移动数据和「通信共享」，然后打开蓝牙设置页。
2. 双击 `CommShare.exe`。如果提示缺少驱动，点 **安装 Npcap** → **下载并安装**，按向导完成安装。
3. 在电脑上选中手机，点 **配对**。在手机上确认后，将六位配对码输入电脑，点 **确认配对**。
4. 点 **开始共享**。Windows 请求管理员权限时，用当前账户确认。

下载 [Npcap](https://npcap.com/#download) 需要联网，建议出门前装好。建立连接和检查网络时也可能消耗手机流量。

## 开盖后自动连接

配对后，右键单击托盘里的信号图标，勾选 **无网时连接已配对手机**。想让 CommShare 在重启后也能待命，再勾选 **登录后自动启动**。Windows 如果请求管理员权限，请用当前账户确认。

保持 CommShare 在托盘运行。开盖、唤醒或断网时，它会先等 Windows 重连 Wi-Fi。仍然没网时，它会在后台连接手机，无需登录华为账号。这个选项和 **同账号自动连接** 二选一。

点 **停止共享** 或 **取消连接** 后，本次运行会暂停自动连接。点 **开始共享** 可恢复。

## 切换网络

默认情况下，电脑优先用 Wi-Fi 上网。连上手机后仍显示 **使用 Wi-Fi**，说明手机正在待命。Wi-Fi 无法上网时，CommShare 会尝试切到手机。

想马上用手机流量，点 **移动数据**。请保持 Wi-Fi 开启，电脑还要用它和手机直连。

如果面板右下角有 **恢复自动**，说明你手动选过网络。点一下就能恢复自动切换。

收起面板后共享会继续。点系统托盘里的信号图标，或再次双击 `CommShare.exe`，就能打开面板。要断开连接，点 **停止共享**。

---

[反馈问题](https://github.com/flypigJ/commshare/issues) · [从源码构建](https://github.com/flypigJ/commshare/blob/main/docs/BUILD.md) · [第三方许可与图标来源](notices/)

CommShare 是独立开发的实验性项目，与华为公司无隶属关系。
