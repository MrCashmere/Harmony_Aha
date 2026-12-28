using System.Globalization;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using HmsDiscovery;
using HwCommShare.Independent;
using Microsoft.Win32;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Enumeration;

namespace CommShare.Desktop;

internal sealed class SameAccountCoordinator : IDisposable
{
    private readonly SameAccountPolicy policy;
    private readonly Func<bool> canUseSavedPhone;
    private readonly Func<bool> grantReady;
    private readonly Func<bool> hasActiveSession;
    private readonly Func<bool> needsUnboundDiscovery;
    private readonly Action<bool> startAutoSharing;
    private readonly Action<NearbyDevice?> onUnboundCandidate;
    private readonly Action<Action> invokeUi;
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim checkGate = new(1, 1);
    private readonly object watcherGate = new();
    private BluetoothLEAdvertisementWatcher? proximityWatcher;
    private HashSet<ulong> watchedLeAddresses = [];
    private long lastProximityTriggerMs;
    private bool started;
    private bool disposed;

    internal SameAccountCoordinator(
        bool autoConnectEnabled,
        Func<bool> canUseSavedPhone,
        Func<bool> grantReady,
        Func<bool> hasActiveSession,
        Func<bool> needsUnboundDiscovery,
        Action<bool> startAutoSharing,
        Action<NearbyDevice?> onUnboundCandidate,
        Action<Action> invokeUi)
    {
        policy = new(autoConnectEnabled);
        this.canUseSavedPhone = canUseSavedPhone;
        this.grantReady = grantReady;
        this.hasActiveSession = hasActiveSession;
        this.needsUnboundDiscovery = needsUnboundDiscovery;
        this.startAutoSharing = startAutoSharing;
        this.onUnboundCandidate = onUnboundCandidate;
        this.invokeUi = invokeUi;
    }

    internal bool AutoConnectEnabled => policy.AutoConnectEnabled;

    internal void SetAutoConnectEnabled(bool enabled)
    {
        CommShareSettings.AutoConnectSameAccount = enabled;
        policy.SetAutoConnectEnabled(enabled);
        if (!enabled)
        {
            StopProximityWatcher();
            return;
        }
        if (started && !disposed)
        {
            if (!hasActiveSession()) _ = StartProximityWatcherAsync();
            _ = TriggerCheckAsync(proximityOverride: false);
        }
    }

    internal void Start()
    {
        if (started || disposed) return;
        started = true;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        if (policy.AutoConnectEnabled && !hasActiveSession())
            _ = StartProximityWatcherAsync();
        _ = RunStartupCheckAsync();
    }

    private async Task RunStartupCheckAsync()
    {
        try
        {
            await TriggerCheckAsync(proximityOverride: false);
            await Task.Delay(3000, lifetime.Token);
            MemoryTrimmer.TrimWorkingSet(compactLoh: true);
        }
        catch (OperationCanceledException) { }
    }

    internal void NotifyConnected()
    {
        policy.RecordConnected();
        StopProximityWatcher();
    }

    internal void NotifyManualStop()
    {
        policy.RecordManualStop();
        StopProximityWatcher();
    }

    internal void NotifyManualStart() => policy.RecordManualStart();

    internal void NotifyPairingCompleted()
    {
        policy.RecordPairingCompleted();
        _ = StartProximityWatcherAsync();
        _ = TriggerCheckAsync(proximityOverride: false);
    }

    internal void NotifySessionEnd(string? failedAt, bool needsPairing, bool cancelled)
    {
        policy.RecordSessionEnd(failedAt, needsPairing, cancelled, Environment.TickCount64);
        if (policy.AutoConnectEnabled && !cancelled && !needsPairing && failedAt is not ("account-mismatch" or "mobile-rejected" or "direct-rejected"))
            _ = StartProximityWatcherAsync();
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode != PowerModes.Resume || disposed) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(2500, lifetime.Token);
                await StartProximityWatcherAsync();
                await TriggerCheckAsync(proximityOverride: true);
            }
            catch (OperationCanceledException) { }
        });
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        if (disposed) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(1200, lifetime.Token);
                await TriggerCheckAsync(proximityOverride: false);
            }
            catch (OperationCanceledException) { }
        });
    }

    internal async Task TriggerCheckAsync(bool proximityOverride)
    {
        if (disposed || lifetime.IsCancellationRequested) return;
        if (!await checkGate.WaitAsync(0, lifetime.Token)) return;
        try
        {
            if (needsUnboundDiscovery())
            {
                await DiscoverUnboundCandidateAsync(lifetime.Token);
                return;
            }
            if (!policy.CanAutoConnect(canUseSavedPhone(), grantReady(), hasActiveSession(),
                Environment.TickCount64, proximityOverride))
                return;

            using var accountLimit = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            accountLimit.CancelAfter(TimeSpan.FromSeconds(10));
            using var hms = await AccountSession.OpenAsync(accountLimit.Token);
            if (!hms.IsValidNonAnonymous) return;

            if (!TryPrepareExpectedAccountProof(hms, out ulong targetAddress, out bool alreadyVerifiedPeer))
                return;

            // If this paired phone has not yet been cryptographically verified as same-account
            // (e.g., upgraded from 0.1.23), Engine enforces --require-account-proof on SoftBus NodeInfo
            // before Wi-Fi Direct or mobile sharing so it works even while the phone screen is locked.
            if (!alreadyVerifiedPeer && !proximityOverride)
            {
                // Best-effort quick BLE watch (up to 1.5s) to refresh link if phone is unlocked;
                // never blocks locked phones because SoftBus NodeInfo enforces the full 256-bit account hash.
                try
                {
                    using var quick = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                    quick.CancelAfter(TimeSpan.FromMilliseconds(1500));
                    await AccountScan.WatchAsync(TimeSpan.FromMilliseconds(1200), null,
                        invitePairedPhones: true, quick.Token, stopWhen: m => m.IsPairedPhone(targetAddress));
                }
                catch (Exception) { }
            }

            if (!policy.CanAutoConnect(canUseSavedPhone(), grantReady(), hasActiveSession(),
                Environment.TickCount64, proximityOverride))
                return;

            policy.RecordAttempt(Environment.TickCount64);
            invokeUi(() => startAutoSharing(true));
        }
        catch (Exception) { }
        finally { checkGate.Release(); }
    }

    private static bool TryPrepareExpectedAccountProof(AccountSession hms, out ulong targetAddress, out bool alreadyVerifiedPeer)
    {
        targetAddress = 0;
        alreadyVerifiedPeer = false;
        if (!File.Exists(ProductStorage.TargetFile)) return false;
        string targetText = File.ReadAllText(ProductStorage.TargetFile).Trim();
        string compact = targetText.Replace(":", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal);
        if (compact.Length != 12 || !ulong.TryParse(compact, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out targetAddress))
            return false;
        LocalIdentity identity;
        IndependentBinding binding;
        try
        {
            identity = new IndependentIdentityStore(ProductStorage.Pairing).ReadIdentity();
            binding = new IndependentBindingStore(ProductStorage.Pairing).Read();
        }
        catch (Exception ex) when (ex is FileNotFoundException or IOException or InvalidDataException or CryptographicException)
        {
            return false;
        }
        byte[]? expected = null;
        byte[]? verified = null;
        try
        {
            if (identity.DeviceId != binding.OwnDeviceId) return false;
            byte[] context = SameAccountTrustStore.BuildContext(identity.DeviceId, binding.PeerConnDeviceId, targetText);
            expected = hms.ComputeTrustTag(context);
            SameAccountTrustStore.WriteExpectedProof(ProductStorage.Pairing, expected);
            verified = SameAccountTrustStore.ReadVerifiedPeerProof(ProductStorage.Pairing);
            alreadyVerifiedPeer = verified is not null && SameAccountTrustStore.Matches(expected, verified);
            return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(binding.OwnEd25519Seed);
            if (expected is not null) CryptographicOperations.ZeroMemory(expected);
            if (verified is not null) CryptographicOperations.ZeroMemory(verified);
        }
    }

    private async Task DiscoverUnboundCandidateAsync(CancellationToken token)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(12));
            var matches = await AccountScan.WatchAsync(TimeSpan.FromSeconds(10), null,
                invitePairedPhones: true, limit.Token, stopWhen: m => m.PairedPhoneCount > 0);
            if (matches.PairedPhoneCount == 0) return;
            var paired = await DeviceInformation.FindAllAsync(
                BluetoothDevice.GetDeviceSelectorFromPairingState(true),
                [
                    "System.Devices.Aep.DeviceAddress",
                    "System.Devices.Aep.Bluetooth.Cod.Major",
                    "System.Devices.Aep.Manufacturer",
                    "System.Devices.Aep.ModelName"
                ]).AsTask(limit.Token);
            var candidates = new List<NearbyDevice>();
            foreach (var item in paired)
            {
                var device = PhoneDiscovery.Candidate(
                    item.Name,
                    item.Properties.GetValueOrDefault("System.Devices.Aep.DeviceAddress"),
                    item.Properties.GetValueOrDefault("System.Devices.Aep.Bluetooth.Cod.Major"),
                    item.Properties.GetValueOrDefault("System.Devices.Aep.Manufacturer") as string,
                    item.Properties.GetValueOrDefault("System.Devices.Aep.ModelName") as string);
                if (device is null) continue;
                if (ulong.TryParse(device.Address.Replace(":", "", StringComparison.Ordinal),
                    NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong addr) &&
                    matches.IsPairedPhone(addr))
                {
                    candidates.Add(device with { AccountCandidate = true });
                }
            }
            if (candidates.Count == 1)
                invokeUi(() => onUnboundCandidate(candidates[0]));
        }
        catch (Exception) { }
    }

    private async Task StartProximityWatcherAsync()
    {
        if (disposed || lifetime.IsCancellationRequested || !policy.AutoConnectEnabled || hasActiveSession()) return;
        try
        {
            if (!File.Exists(ProductStorage.TargetFile)) return;
            string compact = File.ReadAllText(ProductStorage.TargetFile).Trim().Replace(":", "", StringComparison.Ordinal);
            if (compact.Length != 12 || !ulong.TryParse(compact, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong targetAddress))
                return;
            var leAddresses = await AccountScan.PairedLeAddressesForPhoneAsync(targetAddress, lifetime.Token);
            var radio = await BluetoothAdapter.GetDefaultAsync().AsTask(lifetime.Token);
            if (radio is null) return;
            lock (watcherGate)
            {
                if (disposed) return;
                watchedLeAddresses = new HashSet<ulong>(leAddresses);
                if (proximityWatcher is not null) return;
                var watcher = new BluetoothLEAdvertisementWatcher
                {
                    ScanningMode = BluetoothLEScanningMode.Passive,
                    AllowExtendedAdvertisements = radio.IsExtendedAdvertisingSupported
                };
                watcher.Received += OnBleReceived;
                watcher.Start();
                proximityWatcher = watcher;
            }
        }
        catch (Exception) { }
    }

    private void OnBleReceived(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args)
    {
        if (disposed) return;
        bool knownPeer;
        lock (watcherGate) knownPeer = watchedLeAddresses.Contains(args.BluetoothAddress);
        bool huaweiSignal = knownPeer ||
            args.Advertisement.ManufacturerData.Any(m => m.CompanyId == 0x027d) ||
            args.Advertisement.GetSectionsByType(0x16).Any(s => s.Data.Length is 22 or 25 or 26 or 15);
        if (!huaweiSignal) return;
        long now = Environment.TickCount64;
        long prev = Volatile.Read(ref lastProximityTriggerMs);
        if (now - prev < 5000) return;
        if (Interlocked.CompareExchange(ref lastProximityTriggerMs, now, prev) != prev) return;
        if (!policy.CanAutoConnect(canUseSavedPhone(), grantReady(), hasActiveSession(), now, proximityOverride: knownPeer))
            return;
        _ = TriggerCheckAsync(proximityOverride: knownPeer);
    }

    private void StopProximityWatcher()
    {
        BluetoothLEAdvertisementWatcher? watcher;
        lock (watcherGate)
        {
            watcher = proximityWatcher;
            proximityWatcher = null;
        }
        if (watcher is not null)
        {
            watcher.Received -= OnBleReceived;
            try { watcher.Stop(); } catch { }
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        lifetime.Cancel();
        StopProximityWatcher();
        checkGate.Dispose();
        lifetime.Dispose();
    }
}
