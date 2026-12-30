# Build CommShare from source

[Back to CommShare](../README.en.md) · [简体中文](BUILD.md)

## Build the single EXE

On Windows x64, install [PowerShell 7.4 or later](https://github.com/PowerShell/PowerShell/releases) and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). Extract [Wintun 0.14.1](https://www.wintun.net/builds/wintun-0.14.1.zip) outside the repository. This example uses `C:\deps`.

Open PowerShell 7 in the repository root and run these commands.

```powershell
$wintun = 'C:\deps\wintun\bin\amd64\wintun.dll'
.\Publish-SingleFile.ps1 -WintunDll $wintun
```

The resulting file is `out\single-file\CommShare.exe`. The script checks the SHA-256 of the DLL and accepts only the AMD64 build from the official archive. For subsequent builds, pass a new directory such as `-OutputDirectory .\out\build-2` to keep the previous output.

[Publish-SingleFile.ps1](../Publish-SingleFile.ps1) calls [Publish.ps1](../Publish.ps1) to produce a self-contained folder. It then uses the .NET Framework compiler included with Windows to embed that folder and its file hashes in the [launcher](../src/Launcher/Program.cs).

For debugging, you can build just the folder. Keep everything in `out\CommShare-win-x64` together and run `CommShare.exe` from there.

```powershell
.\Publish.ps1 -WintunDll $wintun
```

## Run the tests

```powershell
.\tests\SingleFile.ps1 -Exe .\out\single-file\CommShare.exe
dotnet run --project tests/RawIp/CommShare.Checks.csproj -c Release
dotnet run --project tests/Connection/ConnectionChecks.csproj -c Release
dotnet run --project tests/Popup/PopupChecks.csproj -c Release -- --check-startup
dotnet run --project tests/Popup/PopupChecks.csproj -c Release -- --check-wake
dotnet run --project tests/Popup/PopupChecks.csproj -c Release -- --check-session
dotnet run --project tests/Popup/PopupChecks.csproj -c Release -- --check-dismiss
dotnet run --project tests/Popup/PopupChecks.csproj -c Release -- --check-indicator .\out\indicator-preview
dotnet run --project tests/Popup/PopupChecks.csproj -c Release -- --check-menu .\out\menu-preview
```

The first command checks the package, cache repair and second launch in a temporary directory. The next two cover packet forwarding, route selection, connection state and reconnection. `--check-startup` simulates approval, cancellation and failure to check when the desktop UI starts. `--check-wake` simulates lid events in a hidden window with a test network and sharing engine. To verify internet access over mobile data, [connect a phone](../README.en.md#connect-your-phone).

`--check-session` tests tray status, byte counts and connection failure hints with simulated sessions. `--check-dismiss` verifies that clicking outside the panel hides it and keeps sharing active. `--check-indicator` simulates background changes and delayed layout queries in an isolated window and verifies the native click target. `--check-menu` checks the tray menu and data usage. The last two checks save screenshots.

## Source layout

| Directory | Contents |
| --- | --- |
| [Desktop](../src/Desktop/) | Tray menu, sharing panel and automatic connections |
| [Pairing](../src/Pairing/) and [Identity](../src/Identity/) | Bluetooth pairing and local device identity |
| [HmsDiscovery](../src/account/HmsDiscovery/) | Discovery of devices on the same Huawei account |
| [Engine](../src/Engine/) | Sharing session setup and teardown |
| [RawIp](../src/RawIp/) | IPv4 forwarding and network selection |

The repository excludes Npcap, Wintun and Huawei SDK binaries. Release builds include Wintun. Users install [Npcap](https://npcap.com/#download) separately. Review the [third-party notices](../notices/) and [icon sources](../notices/Signal-icons.txt) before redistributing a build.
