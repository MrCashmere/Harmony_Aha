# CommShare

[简体中文](README.md) | English

CommShare is an experimental Windows x64 tray app for sharing a compatible Huawei phone’s mobile connection. Bluetooth handles discovery and authentication. Wi-Fi Direct carries IPv4 traffic. The phone can stay connected on standby while regular Wi-Fi is online. This independent project is unaffiliated with Huawei.

## Download and run

**[Download CommShare.exe](https://github.com/flypigJ/commshare/releases/latest/download/CommShare.exe)** · [Release notes and SHA-256](https://github.com/flypigJ/commshare/releases/latest)

Use an x64 PC with Windows 10 version 2004 or later, Bluetooth and Wi-Fi Direct. Double-click the EXE to open the panel. It includes .NET 10 and Wintun. The launcher verifies and caches the files under `%LOCALAPPDATA%\CommShare\runtime` and leaves the download folder untouched.

Sharing requires [Npcap](https://npcap.com/#download). If it's missing, select **安装 Npcap** (Install Npcap). After you confirm, CommShare downloads the installer from the official site, verifies it and opens the installation wizard. You can also install it directly from the website. Return to the panel when finished. Check the [Npcap license](https://github.com/nmap/npcap/blob/master/LICENSE) before downloading.

To upgrade, exit the old tray app and launch the new EXE. Existing pairings are preserved. If you use automatic connection at sign-in, keep the EXE in a fixed location and re-enable the option if you move it.

## Connect a phone

1. Enable Bluetooth and Wi-Fi on both devices. Enable mobile data and communication sharing on the phone. Connection checks can use mobile data.
2. Open Bluetooth settings on the phone. In the desktop panel, select the phone and choose **配对** (Pair). Confirm on the phone and enter the six-digit code when prompted.
3. Select **开始共享** (Start sharing) and approve elevation with the same Windows account. The engine manages a temporary adapter, routes and firewall rules. If a phone is already paired, approval may be requested at launch. If you cancel, select Start sharing again.
4. Choose **移动数据** (Mobile data) to use the phone immediately. **恢复自动** (Restore automatic selection) prefers working Wi-Fi again. Stop sharing or exit the tray app when finished.

A compatible HMS Core installation signed in to the same Huawei account prioritizes matching phones. Ordinary Bluetooth pairing also works independently. Same-account auto-connect defaults to on. Connect at Windows sign-in defaults to off. A manual stop pauses automatic reconnection.

## Troubleshooting

| Symptom | What to check |
| --- | --- |
| Connected but still using Wi-Fi | Standby is normal in automatic mode. Select Mobile data, check the highlighted route and load a web page. VPNs, proxies and IPv6 can use other paths. |
| Phone missing or Wi-Fi Direct busy | Keep Wi-Fi enabled. End casting, hotspot or file transfer sessions and reopen Bluetooth settings on the phone. |
| Phone declines sharing | Check mobile data, WLAN and sharing permissions. Try **重新配对** (Pair again) if authentication fails. |
| Can't find the panel | Double-click the EXE again to bring it back or check the hidden tray icons. |
| Npcap download or verification failed | Use the [official website](https://npcap.com/#download) and reopen the panel after installation. |

## Build from source

Use Windows x64, PowerShell 7.4+, the .NET 10 SDK and the official [Wintun 0.14.1](https://www.wintun.net/) archive. Extract the archive outside the repository. Run the following commands from the repository root with the path to the AMD64 DLL.

```powershell
.\Publish-SingleFile.ps1 -WintunDll 'C:\deps\wintun\bin\amd64\wintun.dll'
.\tests\SingleFile.ps1 -Exe .\out\single-file\CommShare.exe
```

The script checks the Wintun digest, builds the self-contained folder with `Publish.ps1` and compiles the launcher with the .NET Framework 4.x compiler supplied by Windows. Use a fresh `-OutputDirectory` for subsequent builds. The single-file version uses the tray and omits the Win+A extension. The package test runs with a temporary cache and does not connect to a phone.

## Privacy and development

Pairing records live under `%LOCALAPPDATA%\CommShare`. Windows DPAPI protects pairing keys for the current user. The engine and session reports live under `%ProgramFiles%\CommShare`. Discovery and pairing use device names and identifiers. Keep those directories, account tokens, pairing codes and raw packet captures private. When reporting an issue, share only the redacted error type, failing stage and OS version.

The tray UI lives in `src/Desktop`, session management in `src/Engine`, and forwarding and route selection in `src/RawIp`. Run the offline networking checks from the repository root.

```powershell
dotnet run --project tests/RawIp/CommShare.Checks.csproj -c Release
```

Compatibility varies by phone, firmware and wireless driver. Verify internet access on real hardware separately. See [notices](notices/) for third-party terms and artwork provenance. The repository omits Npcap, Wintun and Huawei SDK binaries. Check component and artwork rights before redistribution.
