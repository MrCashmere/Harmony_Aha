using System.Globalization;
using System.Security.Cryptography;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Enumeration;
using Windows.Security.Cryptography;

namespace HmsDiscovery;

public enum AccountTrustLevel
{
    Unavailable = 0,
    VerifiedUnlinked = 1,
    VerifiedAndLinked = 2,
}

public sealed record AccountTrustSnapshot(
    AccountTrustLevel Level,
    string SdkVersion,
    bool HasPhoneLink,
    string Summary);

public sealed record IncomingTrustDecision(
    bool Trusted,
    string Reason);

public static class IncomingTrustVerifier
{
    private const string ContainerProperty = "System.Devices.Aep.ContainerId";
    private const string AddressProperty = "System.Devices.Aep.DeviceAddress";
    private const string MajorProperty = "System.Devices.Aep.Bluetooth.Cod.Major";

    public static bool HasLocalPhoneLink => PhoneLink.Exists;

    public static async Task<AccountTrustSnapshot> QueryTrustSnapshotAsync(CancellationToken token = default)
    {
        try
        {
            using var session = await AccountSession.OpenAsync(token);
            if (!session.IsValidNonAnonymous)
                return new AccountTrustSnapshot(AccountTrustLevel.Unavailable, session.SdkVersion, PhoneLink.Exists, "HMS 账号会话无效，当前为普通近场模式");

            if (PhoneLink.Exists)
                return new AccountTrustSnapshot(AccountTrustLevel.VerifiedAndLinked, session.SdkVersion, true,
                    $"同账号已关联 · HMS SDK {session.SdkVersion}");

            return new AccountTrustSnapshot(AccountTrustLevel.VerifiedUnlinked, session.SdkVersion, false,
                $"HMS 已登录（SDK {session.SdkVersion}）· 点击关联同账号手机");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new AccountTrustSnapshot(AccountTrustLevel.Unavailable, "", PhoneLink.Exists,
                $"普通近场模式 · {ex.Message}");
        }
    }

    public static async Task<IncomingTrustDecision> VerifyIncomingGattPeerAsync(
        string gattDeviceId,
        AccountMatches? liveBroadcastMatches = null,
        CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(gattDeviceId))
            return new IncomingTrustDecision(false, "缺少来电蓝牙设备标识");

        try
        {
            using var session = await AccountSession.OpenAsync(token);
            if (!session.IsValidNonAnonymous)
                return new IncomingTrustDecision(false, "HMS 登录会话无效");

            byte[]? v1Tag = await PhoneLink.ReadAsync(token);
            byte[]? v2Tag = await PhoneLink.ReadContainerTagAsync(token);
            if (v1Tag == null && v2Tag == null)
                return new IncomingTrustDecision(false, "本机尚未建立同账号手机关联");

            using var ble = await BluetoothLEDevice.FromIdAsync(gattDeviceId).AsTask(token);
            if (ble == null)
                return new IncomingTrustDecision(false, "无法解析来电 BLE 设备");

            Guid? incomingContainer = null;
            try
            {
                var info = await DeviceInformation.CreateFromIdAsync(gattDeviceId, [ContainerProperty]).AsTask(token);
                if (info.Properties.TryGetValue(ContainerProperty, out object? rawCid) && rawCid is Guid cid && cid != Guid.Empty)
                    incomingContainer = cid;
            }
            catch { }

            var classicItems = await DeviceInformation.FindAllAsync(
                BluetoothDevice.GetDeviceSelectorFromPairingState(true),
                [ContainerProperty, AddressProperty, MajorProperty]).AsTask(token);

            var pairedPhones = new List<(ulong Address, Guid Container)>();
            foreach (var item in classicItems)
            {
                if (Convert.ToInt32(item.Properties.GetValueOrDefault(MajorProperty)) != (int)BluetoothMajorClass.Phone)
                    continue;
                if (item.Properties.GetValueOrDefault(ContainerProperty) is Guid id && id != Guid.Empty &&
                    item.Properties.GetValueOrDefault(AddressProperty) is string mac &&
                    ulong.TryParse(mac.Replace(":", "").Replace("-", ""), NumberStyles.AllowHexSpecifier,
                        CultureInfo.InvariantCulture, out ulong addr) && addr is > 0 and < 0xffffffffffff)
                {
                    pairedPhones.Add((addr, id));
                }
            }

            return EvaluateIncomingTrust(
                hasValidSession: session.IsValidNonAnonymous,
                accountDigest: session.Digest,
                incomingLeAddress: ble.BluetoothAddress,
                incomingLeType: ble.BluetoothAddressType,
                incomingContainer: incomingContainer,
                incomingIsPaired: ble.DeviceInformation.Pairing.IsPaired,
                pairedClassicPhones: pairedPhones.Distinct().ToArray(),
                savedV1Tag: v1Tag,
                savedV2ContainerTag: v2Tag,
                liveBroadcastMatches: liveBroadcastMatches);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new IncomingTrustDecision(false, $"同账号核验未通过：{ex.Message}");
        }
    }

    internal static IncomingTrustDecision EvaluateIncomingTrust(
        bool hasValidSession,
        ReadOnlySpan<byte> accountDigest,
        ulong incomingLeAddress,
        BluetoothAddressType incomingLeType,
        Guid? incomingContainer,
        bool incomingIsPaired,
        IReadOnlyList<(ulong Address, Guid Container)> pairedClassicPhones,
        byte[]? savedV1Tag,
        byte[]? savedV2ContainerTag,
        AccountMatches? liveBroadcastMatches)
    {
        if (!hasValidSession || accountDigest.Length != 32)
            return new IncomingTrustDecision(false, "HMS 官方登录未核验");

        if (savedV1Tag == null && savedV2ContainerTag == null)
            return new IncomingTrustDecision(false, "尚未关联本机同账号手机");

        if (pairedClassicPhones.Count != 1)
            return new IncomingTrustDecision(false, pairedClassicPhones.Count == 0 ? "未找到已配对手机" : "存在多部已配对手机，需手动确认");

        var phone = pairedClassicPhones[0];
        if (liveBroadcastMatches?.Rejected.Contains(incomingLeAddress) == true)
            return new IncomingTrustDecision(false, "蓝牙广播存在账号冲突");

        // Path A: live same-account BLE broadcast matches incoming endpoint + DPAPI v1/v2 tag
        if (liveBroadcastMatches != null &&
            (liveBroadcastMatches.IsCandidate(incomingLeAddress, incomingLeType) ||
             (incomingContainer == phone.Container && liveBroadcastMatches.IsPairedPhone(phone.Address))))
        {
            bool v1Matched = false;
            if (savedV1Tag != null)
            {
                foreach (ulong devHint in liveBroadcastMatches.Devices.Values.Distinct())
                {
                    if (CryptographicOperations.FixedTimeEquals(savedV1Tag, PhoneLink.Tag(accountDigest, devHint, phone.Address, phone.Container)))
                    {
                        v1Matched = true;
                        break;
                    }
                }
            }
            bool v2Matched = savedV2ContainerTag != null &&
                             incomingContainer == phone.Container &&
                             CryptographicOperations.FixedTimeEquals(savedV2ContainerTag, PhoneLink.ContainerTag(accountDigest, phone.Address, phone.Container));
            if (v1Matched || v2Matched)
                return new IncomingTrustDecision(true, "同账号广播与本机加密关联双重核验通过");
        }

        // Path B: paired BLE device shares exact Windows ContainerId with linked phone + v2 HMAC keyed by live HMS account digest
        if (incomingIsPaired &&
            incomingContainer is Guid cid && cid != Guid.Empty && cid == phone.Container &&
            savedV2ContainerTag != null &&
            CryptographicOperations.FixedTimeEquals(savedV2ContainerTag, PhoneLink.ContainerTag(accountDigest, phone.Address, phone.Container)))
        {
            return new IncomingTrustDecision(true, "同账号已配对手机容器核验通过");
        }

        return new IncomingTrustDecision(false,
            $"来电设备未通过同账号关联核验，需手动确认（paired={incomingIsPaired}, containerMatch={incomingContainer == phone.Container}, type={incomingLeType}, liveAds={liveBroadcastMatches?.AddressCount ?? 0}）");
    }
}

/// <summary>
/// Lightweight background BLE watcher that feeds observed Huawei same-account ads into AccountScan
/// without broadcasting ShareInvitation, so it never conflicts with IntelAdvertisement or GATT hosting.
/// </summary>
public sealed class PassiveAccountObserver : IDisposable
{
    private readonly AccountScan scan;
    private readonly BluetoothLEAdvertisementWatcher watcher;
    private bool disposed;

    private PassiveAccountObserver(AccountScan scan, BluetoothLEAdvertisementWatcher watcher)
    {
        this.scan = scan;
        this.watcher = watcher;
    }

    public static async Task<PassiveAccountObserver?> TryStartAsync(CancellationToken token = default)
    {
        AccountScan? scan = null;
        try
        {
            var radio = await BluetoothAdapter.GetDefaultAsync().AsTask(token);
            if (radio == null) return null;
            scan = await AccountScan.StartAsync(token);
            var watcher = new BluetoothLEAdvertisementWatcher
            {
                ScanningMode = BluetoothLEScanningMode.Passive,
                AllowExtendedAdvertisements = radio.IsExtendedAdvertisingSupported
            };
            var observer = new PassiveAccountObserver(scan, watcher);
            watcher.Received += observer.OnReceived;
            watcher.Start();
            return observer;
        }
        catch
        {
            scan?.Dispose();
            return null;
        }
    }

    private void OnReceived(BluetoothLEAdvertisementWatcher _, BluetoothLEAdvertisementReceivedEventArgs args)
    {
        if (disposed) return;
        try
        {
            foreach (var part in args.Advertisement.GetSectionsByType(0x16))
            {
                if (part.Data.Length is not (22 or 25 or 26 or 15)) continue;
                CryptographicBuffer.CopyToByteArray(part.Data, out byte[] raw);
                if (raw is [0xee, 0xfd, ..]) scan.Observe(args.BluetoothAddress, args.BluetoothAddressType, raw);
                else if (raw is [0x35, 0xfe, ..]) scan.Observe(args.BluetoothAddress, args.BluetoothAddressType, raw[2..]);
            }
            foreach (var part in args.Advertisement.ManufacturerData)
            {
                if (part.CompanyId != 0x027d || part.Data.Length is not (13 or 24)) continue;
                CryptographicBuffer.CopyToByteArray(part.Data, out byte[] raw);
                scan.Observe(args.BluetoothAddress, args.BluetoothAddressType, raw);
            }
        }
        catch { }
    }

    public Task<AccountMatches> SnapshotAsync(CancellationToken token = default) => scan.SnapshotAsync(token);

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try
        {
            watcher.Received -= OnReceived;
            watcher.Stop();
        }
        catch { }
        scan.Dispose();
    }
}
