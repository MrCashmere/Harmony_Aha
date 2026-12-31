using Android.Bluetooth;
using Android.Content;
using HwCommShare.Independent;
using JUuid = Java.Util.UUID;

namespace CommShare.Receiver;

internal static class Radio
{
    internal static BluetoothAdapter Adapter(Context context) =>
        (context.GetSystemService(Context.BluetoothService) as BluetoothManager)?.Adapter
            ?? throw new ShareError("bt-missing");

    internal static async Task<StreamRfcomm> ConnectAsync(Context context, string peer, CancellationToken ct)
    {
        var adapter = Adapter(context);
        if (!adapter.IsEnabled) throw new ShareError("bt-off");
        if (!GoLink.IsDeviceAddress(peer)) throw new ShareError("bt-address");
        var device = adapter.GetRemoteDevice(peer)!;
        if (adapter.IsDiscovering) adapter.CancelDiscovery();
        using var service = JUuid.FromString(SoftBusFrames.ServiceId.ToString("D"));
        var socket = device.CreateRfcommSocketToServiceRecord(service) ?? throw new ShareError("rfcomm");
        void Close()
        {
            try { socket.Close(); }
            finally { socket.Dispose(); }
        }
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            using var registration = deadline.Token.Register(() => { try { socket.Close(); } catch (Exception) { } });
            await Task.Run(socket.Connect, deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            // Never claim a radio address if the system redacts it.
            ulong? own = null;
            try
            {
                if (adapter.Address is string s && GoLink.IsDeviceAddress(s))
                    own = Convert.ToUInt64(s.Replace(":", ""), 16);
            }
            catch (Java.Lang.SecurityException) { }
            return new StreamRfcomm(socket.InputStream!, socket.OutputStream!, Close, own);
        }
        catch
        {
            try { Close(); } catch (Exception) { }
            ct.ThrowIfCancellationRequested();
            throw new ShareError("rfcomm");
        }
    }
}
