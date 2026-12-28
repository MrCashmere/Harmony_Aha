using System.Globalization;
using System.Security.Cryptography;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Enumeration;
using Windows.Security.Cryptography;

namespace HmsDiscovery;

public sealed class AccountScan : IDisposable
{
    private readonly AccountSession session;
    private readonly AccountHints hints = new();
    private readonly object gate = new();
    private readonly SemaphoreSlim endpointGate = new(1, 1);
    private bool closed;
    private AccountMatches? completed;
    private (ulong Address, Guid Container)? singlePhone;
    private (ulong Address, Guid Container)[]? cachedLe;
    private (ulong Address, Guid Container)[]? cachedPhones;
    private byte[]? cachedTag;
    private const string Container = "System.Devices.Aep.ContainerId";
    private const string Address = "System.Devices.Aep.DeviceAddress";
    private const string Major = "System.Devices.Aep.Bluetooth.Cod.Major";

    private AccountScan(AccountSession account) => session = account;
    public static async Task<AccountScan> StartAsync(CancellationToken token) =>
        new(await AccountSession.OpenAsync(token));

    public void Observe(ulong address, BluetoothAddressType type, ReadOnlySpan<byte> data)
    {
        lock (gate)
        {
            if (!closed) hints.Add(new(address, type), data, session.Digest);
        }
    }

    private bool ObserveChanged(ulong address, BluetoothAddressType type, ReadOnlySpan<byte> data)
    {
        lock (gate)
        {
            if (closed) return false;
            int before = hints.ObservationStamp;
            hints.Add(new(address, type), data, session.Digest);
            return hints.ObservationStamp != before;
        }
    }

    private async Task EnsureEndpointsLoadedAsync(CancellationToken token)
    {
        if (cachedLe is not null && cachedPhones is not null) return;
        await endpointGate.WaitAsync(token);
        try
        {
            if (cachedLe is not null && cachedPhones is not null) return;
            cachedLe = await PairedAsync(false, token);
            cachedPhones = await PairedAsync(true, token);
            if (cachedPhones.Length == 1) singlePhone = cachedPhones[0];
            cachedTag = await PhoneLink.ReadAsync(token);
        }
        finally { endpointGate.Release(); }
    }

    public async Task<AccountMatches> SnapshotAsync(CancellationToken token)
    {
        AccountMatches result;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            result = hints.Resolve();
        }
        if (result.AddressCount != 0)
        {
            await EnsureEndpointsLoadedAsync(token);
            lock (gate)
            {
                if (!closed) Link(result, cachedLe!, cachedPhones!, session.Digest, cachedTag);
            }
        }
        return result;
    }

    private static IEnumerable<(ulong Address, Guid Container)> Endpoints(IEnumerable<DeviceInformation> items, bool phones)
    {
        foreach (var item in items)
        {
            if (phones && Convert.ToInt32(item.Properties.GetValueOrDefault(Major)) != (int)BluetoothMajorClass.Phone)
                continue;
            if (item.Properties.GetValueOrDefault(Container) is Guid id && id != Guid.Empty &&
                item.Properties.GetValueOrDefault(Address) is string mac &&
                ulong.TryParse(mac.Replace(":", "").Replace("-", ""), NumberStyles.AllowHexSpecifier,
                    CultureInfo.InvariantCulture, out ulong value) && value is > 0 and < 0xffffffffffff)
                yield return (value, id);
        }
    }

    private static async Task<(ulong Address, Guid Container)[]> PairedAsync(bool phones, CancellationToken token)
    {
        string selector = phones ? BluetoothDevice.GetDeviceSelectorFromPairingState(true) :
            BluetoothLEDevice.GetDeviceSelectorFromPairingState(true);
        var items = await DeviceInformation.FindAllAsync(selector, [Container, Address, Major]).AsTask(token);
        return Endpoints(items, phones).Distinct().ToArray();
    }

    internal static void Link(AccountMatches result, IEnumerable<(ulong Address, Guid Container)> lowEnergy,
        IEnumerable<(ulong Address, Guid Container)> classic, ReadOnlySpan<byte> digest, byte[]? tag)
    {
        var le = lowEnergy.Distinct().GroupBy(x => x.Address).Where(g => g.Count() == 1).Select(g => g.Single()).ToArray();
        var phones = classic.Distinct().GroupBy(x => x.Container).Where(g => g.Count() == 1)
            .Select(g => g.Single()).GroupBy(x => x.Address).Where(g => g.Count() == 1).Select(g => g.Single());
        foreach (var phone in phones)
        {
            var related = le.Where(x => x.Container == phone.Container).Select(x => x.Address).ToArray();
            if (related.Any(result.Rejected.Contains)) continue;
            bool matched = result.Observed.Any(id => related.Contains(id.Address));
            if (tag != null)
                foreach (ulong device in result.Devices.Values.Distinct())
                    matched |= CryptographicOperations.FixedTimeEquals(tag, PhoneLink.Tag(digest, device, phone.Address, phone.Container));
            if (!matched) continue;
            result.Classic.Add(phone.Address);
            if (result.Observed.Any(id => related.Contains(id.Address))) result.RelatedLe.UnionWith(related);
        }
    }

    public async Task<AccountMatches> FinishAsync(CancellationToken token)
    {
        AccountMatches result;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            closed = true;
            result = hints.Resolve();
        }
        if (result.AddressCount != 0)
        {
            var le = await PairedAsync(false, token);
            var phones = await PairedAsync(true, token);
            if (phones.Length == 1) singlePhone = phones[0];
            var tag = await PhoneLink.ReadAsync(token);
            Link(result, le, phones, session.Digest, tag);
            if (tag != null && phones.Length == 1 && result.IsPairedPhone(phones[0].Address) && !PhoneLink.ContainerTagExists)
            {
                try { await PhoneLink.SaveContainerTagAsync(PhoneLink.ContainerTag(session.Digest, phones[0].Address, phones[0].Container), token); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        await session.VerifyUnchangedAsync(token);
        completed = result;
        return result;
    }

    public static async Task<ulong[]> PairedLeAddressesForPhoneAsync(ulong classicPhoneAddress, CancellationToken token)
    {
        var phones = await PairedAsync(true, token);
        var match = phones.Where(p => p.Address == classicPhoneAddress).ToArray();
        if (match.Length != 1) return [];
        Guid container = match[0].Container;
        if (phones.Count(p => p.Container == container) != 1) return [];
        var le = await PairedAsync(false, token);
        return le.Where(x => x.Container == container).Select(x => x.Address).Distinct().ToArray();
    }

    // Only called on an explicit link command, after the FE35 key exchange.
    public async Task RememberAsync(ulong address, BluetoothAddressType type, CancellationToken token)
    {
        var id = new Endpoint(address, type);
        if (completed == null || !completed.Linkable.Contains(id) || !completed.Devices.TryGetValue(id, out ulong device))
            throw new IOException("没有一致的账号和设备广播，无法关联。");
        var phones = await PairedAsync(true, token);
        if (phones.Length != 1 || singlePhone != phones[0])
            throw new IOException("扫描和握手期间必须始终只有同一部已配对手机，未保存关联。");
        await session.VerifyUnchangedAsync(token);
        await PhoneLink.SaveAsync(PhoneLink.Tag(session.Digest, device, phones[0].Address, phones[0].Container), token);
        await PhoneLink.SaveContainerTagAsync(PhoneLink.ContainerTag(session.Digest, phones[0].Address, phones[0].Container), token);
    }

    public static void Forget() => PhoneLink.Forget();

    public static Task<AccountMatches> ScanAsync(TimeSpan duration, CancellationToken token) =>
        WatchAsync(duration, onProgress: null, invitePairedPhones: false, stopWhen: null, token: token);

    public static async Task<AccountMatches> WatchAsync(TimeSpan duration, Action<AccountMatches>? onProgress,
        bool invitePairedPhones, CancellationToken token, Func<AccountMatches, bool>? stopWhen = null)
    {
        using var scan = await StartAsync(token);
        await scan.EnsureEndpointsLoadedAsync(token);
        var radio = await BluetoothAdapter.GetDefaultAsync().AsTask(token) ?? throw new IOException("未找到蓝牙适配器。");
        var watcher = new BluetoothLEAdvertisementWatcher
        {
            ScanningMode = BluetoothLEScanningMode.Active, AllowExtendedAdvertisements = radio.IsExtendedAdvertisingSupported
        };
        bool shouldInvite = PhoneLink.Exists || (invitePairedPhones && scan.cachedPhones is { Length: > 0 });
        using var invitation = shouldInvite ? new ShareInvitation(radio.BluetoothAddress) : null;
        var stopped = new TaskCompletionSource<BluetoothError>(TaskCreationOptions.RunContinuationsAsynchronously);
        var earlyDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int pendingSnapshot = 0;
        void TriggerSnapshot()
        {
            if (onProgress is null && stopWhen is null) return;
            if (Interlocked.Exchange(ref pendingSnapshot, 1) != 0) return;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(120, token);
                    Interlocked.Exchange(ref pendingSnapshot, 0);
                    var snapshot = await scan.SnapshotAsync(token);
                    if (snapshot.AddressCount > 0 || snapshot.PairedPhoneCount > 0)
                    {
                        onProgress?.Invoke(snapshot);
                        if (stopWhen?.Invoke(snapshot) == true) earlyDone.TrySetResult();
                    }
                }
                catch (Exception) { Interlocked.Exchange(ref pendingSnapshot, 0); }
            });
        }
        void Received(BluetoothLEAdvertisementWatcher _, BluetoothLEAdvertisementReceivedEventArgs args)
        {
            bool changed = false;
            void Observe(byte[] data) => changed |= scan.ObserveChanged(args.BluetoothAddress, args.BluetoothAddressType, data);
            foreach (var part in args.Advertisement.GetSectionsByType(0x16))
            {
                if (part.Data.Length is not (22 or 25 or 26 or 15)) continue;
                CryptographicBuffer.CopyToByteArray(part.Data, out byte[] raw);
                if (raw is [0xee, 0xfd, ..]) Observe(raw);
                else if (raw is [0x35, 0xfe, ..]) Observe(raw[2..]);
            }
            foreach (var part in args.Advertisement.ManufacturerData)
            {
                if (part.CompanyId != 0x027d || part.Data.Length is not (13 or 24)) continue;
                CryptographicBuffer.CopyToByteArray(part.Data, out byte[] raw);
                Observe(raw);
            }
            if (changed) TriggerSnapshot();
        }
        watcher.Received += Received;
        watcher.Stopped += (_, e) => stopped.TrySetResult(e.Error);
        try
        {
            watcher.Start();
            invitation?.Start();
            var timeout = Task.Delay(duration, token);
            var completedTask = await Task.WhenAny(timeout, stopped.Task, earlyDone.Task);
            if (completedTask == stopped.Task)
                throw new IOException($"蓝牙扫描中止（{await stopped.Task}）。");
            if (completedTask == timeout) await timeout;
        }
        finally { watcher.Received -= Received; watcher.Stop(); }
        return await scan.FinishAsync(token);
    }

    public void Dispose()
    {
        lock (gate) { closed = true; completed = null; session.Dispose(); }
        endpointGate.Dispose();
    }
}
