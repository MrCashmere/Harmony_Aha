# CommShare

Use your Huawei phone’s mobile data on a Windows PC without turning on the phone’s hotspot.

**[Download CommShare.exe](https://github.com/flypigJ/commshare/releases/latest/download/CommShare.exe)** (Windows x64) · [Release notes](https://github.com/flypigJ/commshare/releases/latest) · [FAQ](https://github.com/flypigJ/commshare/blob/main/docs/FAQ.en.md) · [简体中文](README.md)

<p>
  <img src="https://raw.githubusercontent.com/flypigJ/commshare/main/docs/images/wifi.png" width="256" alt="CommShare with Wi-Fi selected">
  <img src="https://raw.githubusercontent.com/flypigJ/commshare/main/docs/images/mobile-data.png" width="256" alt="Mobile data selected, with upload and download indicators beside the signal bars">
</p>

## Connect your phone

Your Huawei phone must support 通信共享 (communication sharing). You’ll need Bluetooth, Wi-Fi Direct and an x64 PC running Windows 10 (version 2004 or later) or Windows 11. The app is in Chinese.

1. Turn on Bluetooth on both devices. On the phone, enable Wi-Fi, mobile data and 通信共享, then open Bluetooth settings. CommShare tries to turn on the PC’s Wi-Fi when searching for or connecting to a phone.
2. Double-click `CommShare.exe` and approve the administrator prompt with your current Windows account. The panel opens after approval.
3. On the PC, select your phone and click **开始配对** (Start pairing). Confirm on your phone, enter the six-digit code on the PC and click **确认配对** (Confirm pairing).
4. Click **开始共享** (Start sharing). If Npcap is missing, choose **Download and install** in the Windows dialog and follow the wizard. CommShare continues connecting after setup. Choose **Cancel** to return to the panel.

If you’ll be offline when you first use CommShare, install [Npcap](https://npcap.com/#download) ahead of time. Connecting and checking for internet access can use mobile data.

## Connect when you open the lid

After pairing, right-click the blue CommShare icon in the tray and select **无网时连接已配对手机** (Connect to the paired phone when offline). To keep CommShare available after a restart, also select **登录后自动启动** (Start at sign-in). Approve any Windows administrator prompt with your current account.

Leave CommShare running in the tray. When you open the lid, wake the PC or lose connectivity, CommShare gives Windows a moment to reconnect to Wi-Fi. If you’re still offline, it connects to the paired phone in the background. This mode works without a Huawei account and replaces **同账号自动连接** (Same account).

**停止共享** (Stop sharing) and **取消连接** (Cancel connection) pause automatic connections for this run. Click **开始共享** (Start sharing) to resume.

## Switch networks

By default, CommShare prefers Wi-Fi. If the panel says **电脑使用 Wi-Fi** (Using Wi-Fi), your phone is connected and on standby. CommShare tries to switch to your phone if Wi-Fi loses internet access, even when the PC remains connected to the access point. Windows notifies you when CommShare connects automatically or switches to the phone automatically.

To use your phone right away, click **移动数据** (Mobile data). Keep Wi-Fi on for the direct link to your phone.

The check mark shows your selection. The line below the phone name shows the connection your PC is using, which may differ from the phone’s own default network. Select **自动切换** (Automatic) to prefer Wi-Fi again.

When the PC uses mobile data, signal bars appear in the usual Windows Wi-Fi icon position. The arrows update once per second and show uploads and downloads independently. The label shows **4G** for a 4G reading, **5A** for a 5G reading and stays blank if the phone omits the radio type. The 5A label does not establish that the phone is using 5G-Advanced. The original network icon returns when the PC switches back to Wi-Fi.

Sharing continues when you dismiss the panel. Click the blue CommShare icon in the system tray or double-click `CommShare.exe` again to reopen it. Click **停止共享** (Stop sharing) to disconnect.

## Mobile data beside Quick Settings

On Windows 11, press **Win+A** to see the **移动数据** (Mobile data) card next to Quick Settings. Click the left half to switch mobile data on or off. Click the arrow to see details, select a network or stop sharing. Drag the icon, arrow or caption to dock the card above or beside the panel. CommShare remembers the relative position.

If Wi-Fi loses internet access and the PC automatically switches to the phone, turning mobile data off selects Wi-Fi again. This keeps the PC on Wi-Fi while it stays connected, even if it is offline. Select **自动切换** to restore automatic switching. With no Wi-Fi connection, turning mobile data off stops sharing.

CommShare owns the card, so it cannot be reordered among Windows tiles. If the Windows layout is unrecognized or space is limited, open CommShare from the tray.

The detail view shows upload, download and total payload bytes over the shared phone link. Your carrier may meter data differently. The last session's totals remain available until you start another connection or exit the app.

---

[Report an issue](https://github.com/flypigJ/commshare/issues) · [Build from source](https://github.com/flypigJ/commshare/blob/main/docs/BUILD.en.md) · [Third-party notices and icons](notices/)

CommShare is an independent, experimental project with no affiliation to Huawei.
