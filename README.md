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

电脑通过手机上网时，信号格显示在任务栏原来的 Wi-Fi 图标位置。左下角的箭头每秒更新一次，分别表示这一秒内的上传和下载。手机回报 4G 时显示 **4G**，回报 5G 时显示 **5A**。5A 是显示用的简称，无法据此判断是否接入了 5G-Advanced。手机未回报制式时标记留空。切回 Wi-Fi 后，Windows 恢复原来的网络图标。

收起面板后共享会继续。点系统托盘里的蓝色通信共享图标，或再次双击 `CommShare.exe`，就能打开面板。要断开连接，点 **停止共享**。

## 在 Win+A 旁查看移动数据

在 Windows 11 上按 **Win+A**，CommShare 会在快速设置旁显示 **移动数据** 卡片。点左边切换移动数据，点右边的箭头查看详情、选择网络或停止共享。按住图标、箭头或文字拖动，松手后卡片会吸附到面板上方或侧边，记住相对位置。

如果 Wi-Fi 无法联网，电脑自动改用手机流量，点左边关闭移动数据会切回 Wi-Fi。只要 Wi-Fi 仍保持连接，即使不能上网，电脑也会继续使用它。点 **自动切换** 可恢复自动选网。没有连接 Wi-Fi 时，关闭移动数据会停止共享。

这张卡片由 CommShare 单独显示，无法和 Windows 内置卡片混排。若系统布局无法识别或屏幕空间不足，请从托盘打开通信共享。

详情页显示本次通过手机共享的上传量、下载量和合计，只统计有效数据，实际计费以运营商为准。停止后可查看上次用量，开始新连接或退出应用后清零。

---

[反馈问题](https://github.com/flypigJ/commshare/issues) · [从源码构建](https://github.com/flypigJ/commshare/blob/main/docs/BUILD.md) · [第三方许可与图标来源](notices/)

CommShare 是独立开发的实验性项目，与华为公司无隶属关系。
