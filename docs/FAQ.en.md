# Frequently asked questions

[Back to CommShare](../README.en.md) · [简体中文](FAQ.md)

## Installation and updates

### Which file do I need?

Download `CommShare.exe` from the [latest release](https://github.com/flypigJ/commshare/releases/latest). It includes the .NET runtime and Wintun. On first launch, CommShare extracts its files to your local user cache and leaves your download folder untouched.

Sharing requires the [Npcap driver](https://npcap.com/#download). Windows prompts you only if Npcap is missing when you click **开始共享** (Start sharing). The dialog follows your Windows display language and supports English, Simplified Chinese and Traditional Chinese. Choose **Download and install** to download the installer from npcap.com and verify its SHA-256 hash. CommShare continues connecting after setup. **Cancel** returns you to the panel. If the download or verification fails, install Npcap from its website and click **开始共享** again. See the [Npcap license](https://github.com/nmap/npcap/blob/master/LICENSE) for terms of use.

### Will I have to pair my phone again after an update?

No. CommShare keeps the pairing under your Windows account. Right-click the blue CommShare icon in the system tray, select **退出** (Exit), then replace the old EXE and open the new one.

**登录后自动连接** (Connect at sign-in, shown as **登录后自动启动** in offline mode) saves the full path to the EXE. Re-enable it in the tray menu after moving or renaming the file.

### Windows says the publisher is unknown

`CommShare.exe` is unsigned. To check the download, open PowerShell in the download folder and compare the result of this command with the SHA-256 listed for [your release](https://github.com/flypigJ/commshare/releases).

```powershell
Get-FileHash .\CommShare.exe -Algorithm SHA256
```

### Why does CommShare need administrator privileges?

The sharing engine needs to configure a virtual adapter, routes and temporary firewall rules. Windows asks you to approve `CommShare.exe`. Once approved, CommShare runs its packaged preparation script through Windows PowerShell. The tray panel keeps its original privileges.

CommShare requests approval at startup, including when it starts at sign-in. Use your current Windows account. If you decline or cancel, CommShare exits without showing a panel or tray icon. To try again, reopen `CommShare.exe`.

Reopening the panel or starting sharing reuses the approval while CommShare runs. The official Npcap installer requests its own approval during driver installation.

## Pairing and automatic connections

### Do I need a Huawei account?

You can pair over Bluetooth without signing in. Right-click the tray icon to choose one automatic connection mode.

| Tray menu item | When it connects |
| --- | --- |
| 同账号自动连接 (Same account) | On by default. CommShare tries to connect to a nearby paired phone if the PC has a compatible version of HMS Core and both devices use the same Huawei account. |
| 无网时连接已配对手机 (Connect when offline) | Off by default. Checks for internet access on startup, lid open, resume and network changes. Connects to the paired phone without requiring a Huawei account. |

**登录后自动连接** (Connect at sign-in) is a separate startup option, off by default. It launches CommShare at Windows sign-in and tries to connect to the last paired phone. In offline mode, it appears as **登录后自动启动** (Start at sign-in) and checks connectivity first.

### Why is there a delay after I open the lid?

Keep Bluetooth and Wi-Fi on and leave CommShare running in the tray with administrator approval. CommShare waits about 0.8 seconds to confirm a disconnection. If Windows is joining Wi-Fi or reports local access only, it allows about four more seconds for recovery. Phone verification and link setup take additional time.

CommShare checks Windows network status without scanning for hotspots. It waits if Wi-Fi is online, a wired default route exists or the default network status is unclear. Click **开始共享** (Start sharing) to connect manually.

Clicking **停止共享** (Stop sharing) pauses automatic reconnection. Click **开始共享** (Start sharing) to reconnect.

### Why did the PC switch to my phone while Wi-Fi was still connected?

In **自动切换** (Automatic) mode, CommShare checks the Wi-Fi adapter itself. If Wi-Fi is the only regular default route and Windows reports local access or a captive portal for about four seconds, CommShare tries to use the phone. It returns to Wi-Fi after about two seconds of stable recovery. To sign in to a hotel or campus network, select **Wi-Fi** manually.

An automatic connection notification means the phone is available. A switch notification means the PC is using it. Windows may combine both messages in one notification. Banner visibility follows your Windows notification settings and Do Not Disturb.

The arrows track TCP and UDP payload sent and received through the phone. TCP acknowledgements alone do not light the upload arrow. Both arrows light up if both directions carry data in the same sampling interval.

### My phone doesn’t appear or pairing fails

Unlock the phone and leave its Bluetooth settings open. Check that Bluetooth is enabled on your PC, then click **重新搜索** (Search again). If the panel says the Bluetooth channel is busy, turn your phone’s Bluetooth off and back on.

CommShare tries to enable Wi-Fi on the PC before discovery and connection. If Windows denies access or a hardware switch disables Wi-Fi, turn it on manually and try again.

After a timeout, use the new six-digit code shown on your phone. If you see **手机未接受原配对** (Phone rejected the previous pairing), check that you’ve selected the right device before you click **重新配对** (Pair again). If you see **手机不支持此配对方式** (Pairing method unsupported), include the phone model and OS version when reporting the issue.

### How do I switch phones?

Stop sharing, click **更换手机** (Change phone) → **清除配对** (Clear pairing), then choose the new phone. This clears the pairing that CommShare saved on this PC.

## Paired but unable to get online

| Panel message | What to try |
| --- | --- |
| Wi-Fi 直连被占用，请结束投屏或热点 (Wi-Fi Direct busy) | Stop wireless casting, hotspots or direct file transfers. Leave Wi-Fi enabled on both devices and click **重新连接** (Reconnect). |
| 请检查手机 Wi-Fi 是否已开启 (Check Wi-Fi on the phone) | Enable WLAN on your phone. You can leave it disconnected from a router. If Wi-Fi is on, check mobile data and 通信共享. A refusal or a Wi-Fi Direct timeout can trigger this suggestion, but neither reveals the phone’s switch state. |
| 手机未允许共享移动数据 (Sharing denied) | Check WLAN, mobile data and 通信共享 on the phone. Make sure the phone itself can get online using mobile data. |
| 其他设备正在使用手机热点 (Hotspot in use) | Disconnect the other devices and turn off the phone’s hotspot. |
| 电脑使用 Wi-Fi (Using Wi-Fi) | The phone is connected but idle. Click **移动数据** (Mobile data), wait for **电脑使用移动数据** (Using mobile data), then try opening a web page. |

CommShare uses Bluetooth for discovery and authentication, then Wi-Fi Direct to carry IPv4 traffic. A VPN, proxy or IPv6 connection may use a different network from the one shown in the panel.

## Reporting a problem

When [opening an issue](https://github.com/flypigJ/commshare/issues), include your CommShare and Windows versions, phone model and OS version, the steps that led to the problem and the message in the panel. Hide device names, Bluetooth addresses and pairing codes in screenshots.

Windows protects pairing keys with DPAPI under your Windows account. The folders below can contain device identifiers and session reports. Please keep them private, along with account tokens and raw packet captures.

| Location | Contents |
| --- | --- |
| `%LOCALAPPDATA%\CommShare\pairing` | Phone details and pairing records |
| `%LOCALAPPDATA%\CommShare\runtime` | Files extracted from the EXE |
| `%ProgramFiles%\CommShare` | Sharing engine and session reports under `Sessions` |
