# CommShare

[简体中文](README.md) | English

CommShare is an experimental Windows x64 tray app for sharing a compatible Huawei phone’s mobile connection. Bluetooth handles discovery and authentication. Wi-Fi Direct carries IPv4 traffic. The phone can stay connected on standby while regular Wi-Fi is online. This independent project is unaffiliated with Huawei.

## Build from source

Use Windows x64, PowerShell 7, the .NET 10 SDK and the official [Wintun 0.14.1](https://www.wintun.net/) archive. Extract the archive outside the repository. From the repository root, substitute the path to the AMD64 DLL below.

```powershell
.\Publish.ps1 -WintunDll 'C:\deps\wintun\bin\amd64\wintun.dll' -NoSymbols
.\out\CommShare-win-x64\CommShare.exe
```

The script verifies the Wintun SHA-256 digest and produces a self-contained app. Keep the output folder intact. For subsequent builds, use a fresh path with `-OutputDirectory`. The standard build uses the tray and omits the Win+A extension. Install [Npcap](https://npcap.com/) separately before launching. Your PC needs Bluetooth and Wi-Fi Direct.

## Connect a phone

1. Enable Bluetooth and Wi-Fi on both devices. Enable mobile data and communication sharing on the phone. Connection checks can use mobile data.
2. Launch CommShare and approve elevation with the same Windows account. The sharing engine manages a temporary adapter, routes and firewall rules. If you cancel, select **准备共享** (Prepare sharing) in the tray.
3. Open Bluetooth settings on the phone. Click the mobile network icon in the Windows notification area, select the phone and choose **配对** (Pair). Confirm on the phone and enter the six-digit code when prompted.
4. Select **开始共享** (Start sharing). Choose **移动数据** (Mobile data) to use the phone immediately. **恢复自动** (Restore automatic selection) prefers working Wi-Fi again. Stop sharing or exit the tray app when finished.

A compatible HMS Core installation signed in to the same Huawei account prioritizes matching phones. Ordinary Bluetooth pairing also works independently. Same-account auto-connect defaults to on. Connect at Windows sign-in defaults to off. A manual stop pauses automatic reconnection.

## Troubleshooting

| Symptom | What to check |
| --- | --- |
| Connected but still using Wi-Fi | Standby is normal in automatic mode. Select Mobile data, check the highlighted route and load a web page. VPNs, proxies and IPv6 can use other paths. |
| Phone missing or Wi-Fi Direct busy | Keep Wi-Fi enabled. End casting, hotspot or file transfer sessions and reopen Bluetooth settings on the phone. |
| Phone declines sharing | Check mobile data, WLAN and sharing permissions. Try **重新配对** (Pair again) if authentication fails. |
| No tray icon | Check hidden icons. Only one instance runs, so relaunching does not open another window. |

## Privacy and development

Pairing records live under `%LOCALAPPDATA%\CommShare`. Windows DPAPI protects pairing keys for the current user. The engine and session reports live under `%ProgramFiles%\CommShare`. Discovery and pairing use device names and identifiers. Keep those directories, account tokens, pairing codes and raw packet captures private. When reporting an issue, share only the redacted error type, failing stage and OS version.

The tray UI lives in `src/Desktop`, session management in `src/Engine`, and forwarding and route selection in `src/RawIp`. Run the offline networking checks from the repository root.

```powershell
dotnet run --project tests/RawIp/CommShare.Checks.csproj -c Release
```

Compatibility varies by phone, firmware and wireless driver. Verify internet access on real hardware separately. See [notices](notices/) for third-party terms and artwork provenance. The repository omits Npcap, Wintun and Huawei SDK binaries. Check component and artwork rights before redistribution.
