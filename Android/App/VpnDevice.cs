using Android.Net;
using Android.OS;
using HwCommShare.Independent;

namespace CommShare.Receiver;

/// <summary>Dispose the Java peer only after explicitly closing Android's TUN file descriptor.</summary>
internal sealed class VpnDevice(VpnService.Builder builder) : IDisposable
{
    private ParcelFileDescriptor? handle = builder.Establish() ?? throw new ShareError("vpn");
    internal int Fd => handle?.Fd ?? throw new ObjectDisposedException(nameof(VpnDevice));

    public void Dispose()
    {
        var descriptor = Interlocked.Exchange(ref handle, null);
        if (descriptor is null) return;
        try { descriptor.Close(); }
        catch (Java.IO.IOException) { throw new ShareError("tun-cleanup"); }
        finally { descriptor.Dispose(); }
    }
}
