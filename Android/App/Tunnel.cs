using System.Buffers.Binary;
using System.Net;
using System.Runtime.InteropServices;
using Android.Net;
using HwCommShare.Independent;

namespace CommShare.Receiver;

internal static class Tunnel
{
    private const string Library = "commroute";

    [DllImport(Library)] private static extern int CSStart(int fd, uint source, int prefix, int index);
    [DllImport(Library)] private static extern void CSStop();
    [DllImport(Library)] private static extern int CSStats(out ulong up, out ulong down);
    [DllImport(Library)] private static extern int CSVerify(uint source, int prefix, int index, uint resolver);
    [DllImport(Library)] internal static extern int CSCheck();

    internal static uint Number(IPAddress address) => BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes());

    internal static async Task VerifyAsync(MobilePath path, CancellationToken ct)
    {
        int result = 1;
        foreach (var dns in path.Dns.Take(2))
        {
            ct.ThrowIfCancellationRequested();
            result = await Task.Run(() => CSVerify(Number(path.Link.Address), path.Link.Prefix,
                path.Link.Index, Number(dns)), ct);
            ct.ThrowIfCancellationRequested();
            if (result == 0) return;
            if (result is 3 or 4) break;
        }
        throw new ShareError(result switch { 2 => "dns", 3 => "tcp", 4 => "tls", _ => "invalid-dns" });
    }

    internal static async Task RunAsync(VpnService service, MobilePath path, Action<ulong, ulong> update, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var config = new VpnService.Builder(service);
        config.SetSession("CommShare");
        config.SetBlocking(false);
        config.SetMetered(true);
        config.SetMtu(1280);
        config.AddAddress("192.0.2.2", 32);
        config.AddRoute("0.0.0.0", 0);
        // No IPv6 family is allowed: Android blocks IPv6 instead of leaking it to another uplink.
        foreach (var dns in path.Dns) config.AddDnsServer(dns.ToString());
        config.AddDisallowedApplication(service.PackageName!);
        using var device = new VpnDevice(config);
        int result = CSStart(device.Fd, Number(path.Link.Address), path.Link.Prefix, path.Link.Index);
        if (result != 0) throw new ShareError("tun", result);
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (CSStats(out ulong up, out ulong down) != 1) throw new ShareError("tun");
                update(up, down);
                await Task.Delay(2000, ct);
            }
        }
        finally { CSStop(); }
    }
}
