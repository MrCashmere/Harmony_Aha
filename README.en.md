<h1 align="center">
  <img src="https://raw.githubusercontent.com/flypigJ/commshare/main/src/Desktop/Assets/Firmware/communicationshare.png" width="60" alt=""><br>
  Aha
</h1>

<p align="center">Use your Huawei phone’s mobile data on macOS, Windows or Android (experimental) without turning on its hotspot.</p>

## Aha for Mac · 「Harmony」

**Apple Silicon · macOS 15 or later**　[Install and build](Mac/README.md) · [User guide](Mac/GUIDE.txt) · [Protocol and validation](Mac/VALIDATION.md) (Chinese)

Aha connects a Mac to a compatible Huawei phone’s mobile data. Enable WLAN, Bluetooth, mobile data and communication sharing on the phone. Leave the personal hotspot off. After pairing, select **开始共享**, keep **用蓝牙发起共享** enabled and choose **先授权再连接**. Stopping a session releases its network changes and attempts to restore the previous Wi-Fi connection.

**1.0.12** starts manual requests over the authenticated Bluetooth link. The phone can grant access and negotiate a data group. Aha verifies the Wi-Fi peer and the system’s IPv4 path. If name resolution fails, Aha can request separate approval to use a verified phone DNS server temporarily. Existing CommShare for Mac pairings are retained.

## Aha for Android · Experimental

**Android 10 or later · arm64-v8a / x86_64**　[Receiver and module](Android/README.md) · [Porting notes](Android/docs/PORTING.md) · [Build and validation](Android/docs/TESTING.md) (Chinese)

The Android receiver uses an APK and a Magisk or KernelSU companion module. Pairing requires a one-time code from the Huawei phone. Sharing uses the Android VPN slot. This source prototype still needs end-to-end testing with a Huawei phone and installation checks on real devices with each root manager. Do not install the repository ZIP as a module.

See the [scope of the new code license](LICENSING.md) and [MIT + No Capture 1.1](LICENSE). The original Windows instructions and download link follow.

## Windows version

<p align="center">
  <a href="https://github.com/flypigJ/commshare/releases/latest/download/CommShare.exe"><img src="https://raw.githubusercontent.com/flypigJ/commshare/main/docs/images/download.svg" alt="Download CommShare.exe for Windows x64" width="202" height="44"></a><br>
  <sub>Windows x64
  · <a href="https://github.com/flypigJ/commshare/releases/latest">Release notes</a>
  · <a href="README.md">简体中文</a></sub>
</p>

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="https://raw.githubusercontent.com/flypigJ/commshare/main/docs/images/panel-dark.png">
    <img src="https://raw.githubusercontent.com/flypigJ/commshare/main/docs/images/panel-light.png" width="268" hspace="8" vspace="4" alt="CommShare tray panel with Mobile data selected">
  </picture>
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="https://raw.githubusercontent.com/flypigJ/commshare/main/docs/images/quick-settings-dark.png">
    <img src="https://raw.githubusercontent.com/flypigJ/commshare/main/docs/images/quick-settings-light.png" width="246" hspace="8" vspace="4" alt="Mobile data settings in Win+A">
  </picture>
</p>

## Connect your phone

Your phone needs HarmonyOS 5 or later. Your PC must support Bluetooth and Wi-Fi Direct and run an x64 edition of Windows 10 (version 2004 or later) or Windows 11.

1. Unlock your phone. Keep Bluetooth, Wi-Fi, mobile data, and **通信共享** (communication sharing) on. Leave Bluetooth settings open.
2. Turn on Bluetooth on your PC. Double-click `CommShare.exe` and approve the administrator prompt.
3. Select your phone on the PC and click **开始配对** (Start pairing). Confirm on your phone. Enter the six-digit authorization code on your PC and click **确认配对** (Confirm pairing).
4. Click **开始共享** (Start sharing). If prompted to install Npcap, select **Download and install**. CommShare resumes the connection automatically after setup.

> Downloading [Npcap](https://npcap.com/#download) requires internet access. We recommend using Wi-Fi for your first connection.

## Switch networks

The line below the phone name shows the active network. The check mark shows your selection. When you see **电脑使用 Wi-Fi**, your phone is connected and on standby.

| Panel option | When to use it |
| --- | --- |
| **自动切换** (Automatic, default) | Prefer Wi-Fi. If Wi-Fi loses internet access, CommShare tries your phone and switches back when Wi-Fi recovers. |
| **Wi-Fi** | Keep using the current Wi-Fi network. |
| **移动数据** (Mobile data) | Use your phone now. Look for [电脑使用移动数据](https://raw.githubusercontent.com/flypigJ/commshare/main/docs/images/mobile-data.png) under its name to confirm the switch. |

Keep Wi-Fi on for both devices while using mobile data.

To disconnect, right-click the tray icon, select **打开通信共享** (Open CommShare), then click **停止共享** (Stop sharing).

## Connect automatically after restarting your PC

After pairing, right-click the tray icon and enable **登录后自动连接** (Connect at sign-in). When you sign in to Windows after a restart, approve the administrator prompt. CommShare will try to connect to the last paired phone.

- To connect only when offline, enable **无网时连接已配对手机** (Connect when offline). The sign-in option then reads **登录后自动启动** (Start at sign-in). After you open the lid, wake the PC, or lose connectivity, CommShare gives Windows time to reconnect to Wi-Fi.
- This mode replaces **同账号自动连接** (Same account).
- **停止共享** (Stop sharing) and **取消连接** (Cancel connection) pause automatic connections for this run. Click **开始共享** (Start sharing) to resume.

Windows notifies you when CommShare automatically connects to the phone or switches to mobile data.

## Manage CommShare in Quick Settings (Win+A)

Complete pairing and driver setup in CommShare. Press <kbd>Win</kbd> + <kbd>A</kbd> to open Quick Settings. On supported systems, the **移动数据** (Mobile data) tile starts in the third position. Drag it to move it. A blue tile means the PC is using your phone.

- Click the icon on the left to use mobile data. Click again to switch back to available Wi-Fi and keep your phone on standby. If Wi-Fi is unavailable, sharing stops.
- Click the arrow on the right to check data usage or switch networks. Select **停止共享** (Stop sharing) to disconnect.

<details>
<summary>Which systems support the tile? Can I use the tray alone?</summary>

The tile uses the bundled Windhawk 1.7.3 extension. CommShare checks the system files against Windows 11 x64 builds `26320.10022`, `26320.10137`, and `26320.10270`. It only attempts to load the tile on a match. The first launch may download Microsoft debug symbols.

Use the tray if the files do not match, another Windhawk instance is running, or the extension fails to load. Exiting CommShare removes the tile. To use the tray alone, set the environment variable `COMMSHARE_NO_TILE` to `1` before starting CommShare.

</details>

---

[Report an issue](https://github.com/flypigJ/commshare/issues) · [Build from source](https://github.com/flypigJ/commshare/blob/main/docs/BUILD.en.md)

CommShare is an independent, experimental project with no affiliation to Huawei.
