using System.Security.Cryptography;
using System.Text;

namespace HwCommShare.Independent;

public interface IPrivateStore
{
    byte[] Seal(byte[] clear);
    byte[] Open(byte[] sealedBytes);
}

// Bind the storage provider to this async flow, including upstream callbacks.
internal static class UserDataProtection
{
    internal static readonly AsyncLocal<IPrivateStore?> Provider = new();
    private static IPrivateStore Current => Provider.Value ?? throw new InvalidOperationException("Missing key store");
    public static byte[] Protect(byte[] plain) => Current.Seal(plain);
    public static byte[] Unprotect(byte[] envelope, int maximum)
    {
        byte[] result = Current.Open(envelope);
        if (result.Length <= maximum) return result;
        CryptographicOperations.ZeroMemory(result);
        throw new InvalidDataException();
    }
}

internal static class Program
{
    // This digest is used only in the upstream in-memory transcript.
    public static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data));
}

public sealed record LocalIdentity(string DeviceId, string SoftBusUuid)
{
    internal static LocalIdentity Load(string directory, bool create)
    {
        string path = Path.Combine(directory, "receiver.sealed");
        if (create && !File.Exists(path))
        {
            Directory.CreateDirectory(directory);
            var bytes = RandomNumberGenerator.GetBytes(64);
            string tmp = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                File.WriteAllBytes(tmp, UserDataProtection.Protect(bytes));
                File.Move(tmp, path, false);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
                File.Delete(tmp);
            }
        }
        if (new FileInfo(path).Length is < 1 or > 2048) throw new InvalidDataException();
        var ids = UserDataProtection.Unprotect(File.ReadAllBytes(path), 64);
        try
        {
            if (ids.Length != 64) throw new InvalidDataException();
            return new(Convert.ToHexString(ids, 0, 32), Convert.ToHexStringLower(ids.AsSpan(32)));
        }
        finally { CryptographicOperations.ZeroMemory(ids); }
    }
}

internal static class ReceiverName
{
    public static string AdvertisedName() => "Android CommShare";
    public static string ProtocolName(string value) => value == AdvertisedName() ? value : throw new ArgumentException();
}

public sealed class PairingUi(Action<string> progress, Func<CancellationToken, Task<byte[]>> request)
{
    private int asked;
    internal void Progress(string eventName) => progress(eventName);
    internal async Task<byte[]> ReadOnceAsync(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref asked, 1) != 0) throw new InvalidOperationException();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(100));
        var pin = await request(timeout.Token).ConfigureAwait(false);
        if (!timeout.IsCancellationRequested && pin.Length == 6 && pin.All(b => b is >= 48 and <= 57)) return pin;
        CryptographicOperations.ZeroMemory(pin);
        ct.ThrowIfCancellationRequested();
        throw new InvalidDataException("Invalid or expired PIN");
    }
}

/// <summary>One isolated local identity per selected remote Bluetooth device.</summary>
public sealed class Profile
{
    private readonly string directory;
    private readonly IPrivateStore store;
    public Profile(string privateDirectory, string deviceAddress, IPrivateStore store)
    {
        if (!GoLink.IsDeviceAddress(deviceAddress)) throw new ArgumentException(nameof(deviceAddress));
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(deviceAddress.ToUpperInvariant())));
        directory = Path.Combine(privateDirectory, hash);
        this.store = store;
    }

    public bool Bound => new IndependentBindingStore(directory).Exists;
    public bool HasLocalData => Directory.Exists(directory);
    public void Forget()
    {
        if (!Directory.Exists(directory)) return;
        var binding = new IndependentBindingStore(directory);
        File.Delete(binding.BindingPath);
        File.Delete(binding.PendingSeedPath);
        File.Delete(Path.Combine(directory, "receiver.sealed"));
        if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
    }

    public async Task<string> PairAsync(StreamRfcomm transport, PairingUi ui, CancellationToken ct)
    {
        if (Bound) throw new InvalidOperationException("Forget the previous binding first");
        var previous = UserDataProtection.Provider.Value;
        UserDataProtection.Provider.Value = store;
        try
        {
            var identity = LocalIdentity.Load(directory, true);
            var result = (Dictionary<string, object?>)await DeviceManagerPairing.RunAsync(
                transport, identity, directory, ui, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            // Local storage alone does not establish that the phone remembers us.
            if (result.GetValueOrDefault("bindingCompleted") is true && Bound) return "BoundLocally";
            return (string?)result.GetValueOrDefault("outcome") ?? "PairingFailed";
        }
        finally { UserDataProtection.Provider.Value = previous; }
    }

    internal (LocalIdentity, IndependentBinding) Load()
    {
        var previous = UserDataProtection.Provider.Value;
        UserDataProtection.Provider.Value = store;
        try
        {
            LocalIdentity identity = LocalIdentity.Load(directory, false);
            var binding = new IndependentBindingStore(directory).Read();
            if (binding.OwnDeviceId == identity.DeviceId && binding.Protocol == IndependentBindingStore.EcSpekeProtocol)
                return (identity, binding);
            CryptographicOperations.ZeroMemory(binding.OwnEd25519Seed);
            throw new InvalidDataException("Different local identity or unsupported profile");
        }
        finally { UserDataProtection.Provider.Value = previous; }
    }
}
