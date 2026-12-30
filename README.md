# CommShare

在 Windows 上用华为手机的移动数据上网，不用开个人热点。

**[下载 CommShare.exe](https://github.com/flypigJ/commshare/releases/latest/download/CommShare.exe)**（Windows x64） · [版本说明](https://github.com/flypigJ/commshare/releases/latest) · [常见问题](https://github.com/flypigJ/commshare/blob/main/docs/FAQ.md) · [English](README.en.md)

<p>
  <img src="https://raw.githubusercontent.com/flypigJ/commshare/main/docs/images/wifi.png" width="256" alt="通信共享面板，当前使用 Wi-Fi">
  <img src="https://raw.githubusercontent.com/flypigJ/commshare/main/docs/images/mobile-data.png" width="256" alt="勾选移动数据，信号格旁显示上行和下行活动">
</p>

## 第一次连接

手机要支持「通信共享」。电脑需运行 x64 版 Windows 10（2004 及以上）或 Windows 11，并支持蓝牙和 Wi-Fi 直连（Wi-Fi Direct）。

1. 打开电脑和手机的蓝牙。在手机上开启 Wi-Fi、移动数据和「通信共享」，然后打开蓝牙设置页。搜索或连接时，CommShare 会尝试自动打开电脑的 Wi-Fi。
2. 双击 `CommShare.exe`，用当前 Windows 账户确认管理员授权。授权通过后才会显示面板。
3. 在电脑上选中手机，点 **开始配对**。在手机上确认后，将六位配对码输入电脑，点 **确认配对**。
4. 点 **开始共享**。如果缺少 Npcap，系统会弹出安装确认框。选择 **下载并安装**，按向导完成安装后会自动继续连接。选择 **取消** 可返回面板。

下载 [Npcap](https://npcap.com/#download) 需要联网，建议出门前装好。建立连接和检查网络时也可能消耗手机流量。

## 开盖后自动连接

配对后，右键单击托盘里的蓝色通信共享图标，打开 **无网时连接已配对手机** 开关。想让 CommShare 在重启后也能待命，再打开 **登录后自动启动**。Windows 如果请求管理员权限，请用当前账户确认。

保持 CommShare 在托盘运行。开盖、唤醒或断网时，它会先等 Windows 重连 Wi-Fi。仍然没网时，它会在后台连接手机，无需登录华为账号。这个选项和 **同账号自动连接** 二选一。

点 **停止共享** 或 **取消连接** 后，本次运行会暂停自动连接。点 **开始共享** 可恢复。

## 切换网络

默认情况下，电脑优先用 Wi-Fi 上网。连上手机后仍显示 **电脑使用 Wi-Fi**，说明手机正在待命。Wi-Fi 已连接但无法上网时，CommShare 也会尝试切到手机。自动连接成功和实际切到手机时，Windows 通知中心会收到提示。

想马上用手机流量，点 **移动数据**。请保持 Wi-Fi 开启，电脑还要用它和手机直连。

勾号表示选择的策略，手机名称下方显示电脑实际使用的网络。点 **自动切换**，即可恢复 Wi-Fi 优先。手机自己的默认网络可能与电脑不同。

电脑通过手机上网时，信号格显示在任务栏原来的 Wi-Fi 图标位置。左下角的箭头每秒更新一次，分别表示这一秒内的上传和下载。手机回报 4G 时显示 **4G**，回报 5G 时显示 **5A**。使用手机网络但蓝牙未回报制式时，图标默认显示 **5A**。这个标记不能用来判断是否接入了 5G 或 5G-Advanced。切回 Wi-Fi 后，Windows 恢复原来的网络图标。

点击面板外部即可收起，通信共享会继续运行。点系统托盘里的蓝色通信共享图标，或再次双击 `CommShare.exe`，就能打开面板。要断开连接，点 **停止共享**。

鼠标悬停在托盘图标上，会显示 **通信共享已连接** 或 **通信共享未连接**。已连接时，电脑仍可能在使用 Wi-Fi，可打开面板确认当前网络。

右键点击托盘图标，即可查看本次共享的总流量、上传量和下载量。只统计经过手机的有效数据，实际计费以运营商为准。停止共享后可以查看上次用量，开始新连接或退出应用后清零。

## 在 Win+A 里用移动数据

带快速设置组件的版本会把 **移动数据** 放在 Wi-Fi、蓝牙所在的网格中，默认在第一排第三格。长按拖动可更改位置。蓝色表示电脑正在走手机网络，**待命** 表示共享已连接、电脑正在使用其他网络。

- 点左边的图标可使用手机流量。再次点击时，如果可用就切回 Wi-Fi 并保持共享待命。没有可用的 Wi-Fi 时会停止共享。
- 点右箭头可在原面板内查看手机、上行和下行流量，选择自动切换、Wi-Fi 或移动数据。要彻底断开，点 **停止共享**。
- 首次配对和驱动安装仍在 CommShare 中完成。

该功能使用随包附带的 Windhawk 1.7.3 扩展，依赖 Windows 内部的快速设置界面。目前只在系统文件匹配的 Windows 11 x64 26320.10022、26320.10137 和 26320.10270 上尝试启用。初次加载可能需要下载微软的界面符号。若系统更新、已有 Windhawk 运行或扩展无法加载，请继续使用托盘。退出 CommShare 后会卸载磁贴。启动前把环境变量 `COMMSHARE_NO_TILE` 设为 `1` 可以只用托盘。

---

[反馈问题](https://github.com/flypigJ/commshare/issues) · [从源码构建](https://github.com/flypigJ/commshare/blob/main/docs/BUILD.md) · [第三方许可与图标来源](notices/)

CommShare 是独立开发的实验性项目，与华为公司无隶属关系。
