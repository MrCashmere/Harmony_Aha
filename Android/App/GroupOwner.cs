using System.Net;
using System.Security.Cryptography;
using Android.Content;
using Android.Net.Wifi;
using Android.Net.Wifi.P2p;
using Android.OS;
using HwCommShare.Independent;

namespace CommShare.Receiver;

internal sealed record GroupInfo(string Device, IPAddress Address, string Ssid, string Password, int Frequency)
{
    public override string ToString() => "Private Wi-Fi Direct group";
}

/// <summary>Only creates an ephemeral group with a new SSID. No existing group is replaced.</summary>
internal sealed class GroupOwner : IAsyncDisposable
{
    private readonly WifiP2pManager manager;
    private readonly WifiP2pManager.Channel channel;
    private readonly ChannelStatus status = new();
    private readonly string name, password;
    private volatile bool requested;
    private volatile GroupInfo? actual;
    public bool Alive => actual is not null && !status.Disconnected;

    internal GroupOwner(Context context)
    {
        var wifi = context.ApplicationContext!.GetSystemService(Context.WifiService) as WifiManager;
        if (wifi?.IsWifiEnabled != true) throw new ShareError("wifi-off");
        manager = context.GetSystemService(Context.WifiP2pService) as WifiP2pManager ?? throw new ShareError("wfd-missing");
        channel = manager.Initialize(context, Looper.MainLooper, status) ?? throw new ShareError("wfd-missing");
        string random = RandomNumberGenerator.GetHexString(10);
        name = "DIRECT-" + random[..2] + "-CS" + random[2..];
        password = RandomNumberGenerator.GetHexString(32);
    }

    // Android may post a final callback *after* Channel.Close() returns.
    // Let the Java listener live until Android releases it. It must never
    // retain the group credentials, the Activity or the VPN service.
    private sealed class ChannelStatus : Java.Lang.Object, WifiP2pManager.IChannelListener
    {
        internal volatile bool Disconnected;
        public void OnChannelDisconnected() => Disconnected = true;
    }

    internal async Task<GroupInfo> CreateAsync(bool fiveGhz, CancellationToken ct)
    {
        if (await GroupAsync(ct) is not null || (await ConnectionAsync(ct))?.GroupFormed is true)
            throw new ShareError("wfd-busy");
        using var builder = new WifiP2pConfig.Builder();
        builder.SetNetworkName(name);
        builder.SetPassphrase(password);
        builder.EnablePersistentMode(false);
        builder.SetGroupOperatingBand(fiveGhz ? Frequency.Band5ghz : Frequency.Band2ghz);
        using var config = builder.Build();
        var call = new Op();
        ct.ThrowIfCancellationRequested();
        requested = true;
        manager.CreateGroup(channel, config, call);
        await call.Done.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        for (int i = 0; i < 28; i++)
        {
            await Task.Delay(400, ct);
            var group = await GroupAsync(ct);
            if (group == null) continue;
            if (!Matches(group)) throw new ShareError("wfd-busy");
            var info = await ConnectionAsync(ct);
            if (info?.GroupFormed != true || !info.IsGroupOwner || group.Frequency == 0 ||
                info.GroupOwnerAddress?.HostAddress is not string addr ||
                !IPAddress.TryParse(addr, out var ip) || ip.Equals(IPAddress.Any) ||
                group.Interface is not string device || !GoLink.IsInterface(device))
                continue;
            if (group.Passphrase is { Length: >= 8 } p && p != password && p.Any(c => c != '*'))
                throw new ShareError("group-config");
            if (group.ClientList?.Count > 0) throw new ShareError("wfd-busy");
            actual = new GroupInfo(device, ip, name, password, group.Frequency);
            return actual;
        }
        throw new ShareError("group-config");
    }

    private bool Matches(WifiP2pGroup? group) => group is { IsGroupOwner: true } && group.NetworkName == name;

    internal async Task ValidateAsync(CancellationToken ct)
    {
        var group = await GroupAsync(ct);
        if (!Alive || !Matches(group) || group!.Interface != actual!.Device ||
            group.ClientList?.Count > 1 || group.Frequency != actual.Frequency)
        {
            status.Disconnected = true;
            throw new ShareError("group-lost");
        }
    }

    private Task<WifiP2pGroup?> GroupAsync(CancellationToken ct)
    {
        var reply = new GroupCallback();
        manager.RequestGroupInfo(channel, reply);
        return reply.Done.Task.WaitAsync(TimeSpan.FromSeconds(4), ct);
    }

    private Task<WifiP2pInfo?> ConnectionAsync(CancellationToken ct)
    {
        var reply = new StateCallback();
        manager.RequestConnectionInfo(channel, reply);
        return reply.Done.Task.WaitAsync(TimeSpan.FromSeconds(4), ct);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!requested) return;
            // A channel may have been cancelled while the group was being created.
            // Confirm ownership again before using Android's unqualified removeGroup.
            for (int i = 0; i < (actual == null ? 5 : 1); i++)
            {
                var live = await GroupAsync(CancellationToken.None);
                if (live == null && actual == null) { await Task.Delay(250); continue; }
                if (Matches(live))
                {
                    var op = new Op();
                    manager.RemoveGroup(channel, op);
                    await op.Done.Task.WaitAsync(TimeSpan.FromSeconds(4));
                    // A successful action callback can precede actual removal.
                    for (int poll = 0; Matches(await GroupAsync(CancellationToken.None)); poll++)
                    {
                        if (poll == 12) throw new ShareError("group-cleanup");
                        await Task.Delay(200);
                    }
                }
                break;
            }
        }
        catch (Exception) { throw new ShareError("group-cleanup"); }
        finally
        {
            status.Disconnected = true;
            actual = null;
            try { channel.Close(); }
            catch (Exception) { throw new ShareError("group-cleanup"); }
            finally { channel.Dispose(); }
        }
    }

    private sealed class Op : Java.Lang.Object, WifiP2pManager.IActionListener
    {
        internal readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void OnSuccess() => Done.TrySetResult();
        public void OnFailure(WifiP2pFailureReason reason) => Done.TrySetException(
            new ShareError(reason == WifiP2pFailureReason.Busy ? "wfd-busy" : "wfd-create", (int)reason));
    }

    private sealed class GroupCallback : Java.Lang.Object, WifiP2pManager.IGroupInfoListener
    {
        internal readonly TaskCompletionSource<WifiP2pGroup?> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void OnGroupInfoAvailable(WifiP2pGroup? group) => Done.TrySetResult(group);
    }

    private sealed class StateCallback : Java.Lang.Object, WifiP2pManager.IConnectionInfoListener
    {
        internal readonly TaskCompletionSource<WifiP2pInfo?> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void OnConnectionInfoAvailable(WifiP2pInfo? info) => Done.TrySetResult(info);
    }
}
