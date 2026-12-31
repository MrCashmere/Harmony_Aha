// Optional local instrumentation. Distinct package, no su or phone pairing.
// Target only a disposable x86_64 emulator. No background or boot triggers.
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Net;
using Android.OS;
using Android.Widget;
using HwCommShare.Independent;
using IPAddress = System.Net.IPAddress;

namespace CommShare.Receiver;

internal static class ResultLog
{
    internal static string Last = "仅测试本应用，不连接手机";
    internal static volatile TaskCompletionSource? Release;
    internal static event Action? Update;
    internal static bool Busy;
    internal static void Report(string message, bool busy = true)
    {
        Last = message;
        Busy = busy;
        Android.Util.Log.Info("CommShareLab", message);
        Update?.Invoke();
    }
}

[Activity(Name="dev.commshare.devicelab.MainActivity", MainLauncher=true, Exported=true)]
public sealed class DeviceActivity : Activity
{
    private Button vpn = null!, group = null!;
    private CheckBox hold = null!;
    private TextView result = null!;
    private int linkIndex;
    protected override void OnCreate(Bundle? bundle)
    {
        base.OnCreate(bundle);
        var content = new LinearLayout(this) { Orientation = Orientation.Vertical };
        content.SetPadding(40, 140, 40, 80);
        content.AddView(new TextView(this) { Text = "CommShare / AOSP lab", TextSize = 24 });
        if (Build.Hardware is "ranchu" or "goldfish")
            linkIndex = Intent?.GetIntExtra("lab_index", 0) ?? 0;
        bool path = linkIndex > 1;
        string about = path
            ? "\n隔离网卡测试。只接收 PathClient 发往 198.51.100.18 的测试流量。请先运行 android_path.sh，确保虚拟网络已就绪。\n"
            : "\n独立测试应用。VPN 只接收本应用发向一个保留测试地址的 IPv4 数据包，最终送到本机回环。建组测试会短暂使用 Wi-Fi Direct。请使用空白模拟器。\n";
        content.AddView(new TextView(this) { Text = about, TextSize = 16 });
        content.AddView(vpn = new Button(this) { Text = path ? $"测试隔离路径 / 接口 {linkIndex}" : "测试 VPN 回环" });
        content.AddView(group = new Button(this) { Text = "测试 Wi-Fi Direct 建组" });
        content.AddView(hold = new CheckBox(this) { Text = "建组后等待 shell 检查，最多 90 秒" });
        content.AddView(result = new TextView(this) { TextSize = 18 });
        vpn.Click += (_, _) =>
        {
            if (ResultLog.Busy) return;
            var manager = (ConnectivityManager)GetSystemService(ConnectivityService)!;
            if (manager.GetNetworkCapabilities(manager.ActiveNetwork)?.HasTransport(TransportType.Vpn) == true)
            { ResultLog.Report("Existing VPN, test skipped", false); return; }
            var ask = VpnService.Prepare(this);
            if (ask != null) StartActivityForResult(ask, 1);
            else LaunchVpn();
        };
        group.Click += (_, _) =>
        {
            if (ResultLog.Release is { } finish) { finish.TrySetResult(); return; }
            if (ResultLog.Busy) return;
            string[] perms = OperatingSystem.IsAndroidVersionAtLeast(33)
                ? ["android.permission.NEARBY_WIFI_DEVICES"]
                : ["android.permission.ACCESS_COARSE_LOCATION","android.permission.ACCESS_FINE_LOCATION"];
            if (perms.Any(p => CheckSelfPermission(p) != Android.Content.PM.Permission.Granted))
                RequestPermissions(perms, 2);
            else RunGroup();
        };
        SetContentView(content);
        ResultLog.Update += Refresh;
        Refresh();
    }
    private void Refresh() => RunOnUiThread(() => {
        result.Text = "\n" + ResultLog.Last;
        vpn.Enabled = hold.Enabled = !ResultLog.Busy;
        group.Enabled = !ResultLog.Busy || ResultLog.Release != null;
        group.Text = ResultLog.Release != null ? "释放直连组" : "测试 Wi-Fi Direct 建组";
    });
    protected override void OnDestroy()
    {
        ResultLog.Update -= Refresh;
        base.OnDestroy();
    }
    public override void OnRequestPermissionsResult(int id, string[] permissions, Android.Content.PM.Permission[] grants)
    {
        base.OnRequestPermissionsResult(id, permissions, grants);
        if (id == 2 && grants.Length > 0 && grants.All(g => g == Android.Content.PM.Permission.Granted)) RunGroup();
    }
    private async void RunGroup()
    {
        if (ResultLog.Busy) return;
        var keep = hold.Checked;
        ResultLog.Report("Requesting isolated 2.4 GHz GO");
        try
        {
            await Task.Run(async () =>
            {
                using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(150));
                await using var owner = new GroupOwner(this);
                var link = await owner.CreateAsync(false, ct.Token);
                using var one = new TcpListener(link.Address, 0);
                using var two = new TcpListener(link.Address, 0);
                one.Start(1);
                two.Start(1);
                if (one.LocalEndpoint.Equals(two.LocalEndpoint)) throw new InvalidOperationException();
                await owner.ValidateAsync(ct.Token);
                ResultLog.Report("GO and two bound TCP listeners ready");
                if (keep)
                {
                    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    ResultLog.Release = release;
                    try
                    {
                        ResultLog.Report("GO ready for shell test");
                        await Task.WhenAny(release.Task, Task.Delay(TimeSpan.FromSeconds(90), ct.Token));
                        await owner.ValidateAsync(ct.Token);
                    }
                    finally { ResultLog.Release = null; }
                }
            });
            ResultLog.Report("PASS / GO, listeners, release", false);
        }
        catch (ShareError e) { ResultLog.Report($"GO / {e.Code} / {e.PhoneCode}", false); }
        catch (Exception e) { ResultLog.Report("GO / " + e.GetType().Name, false); }
    }
    protected override void OnActivityResult(int request, Result code, Intent? data)
    {
        base.OnActivityResult(request, code, data);
        if (request == 1 && code == Result.Ok && VpnService.Prepare(this) == null) LaunchVpn();
    }
    private void LaunchVpn()
    {
        if (ResultLog.Busy) return;
        ResultLog.Report(linkIndex > 1 ? "Starting two-app test" : "Starting single-app self-test");
        using var intent = new Intent(this, typeof(TestVpn));
        intent.PutExtra("lab_index", linkIndex);
        StartForegroundService(intent);
    }
}

[Service(Name="dev.commshare.devicelab.TestVpn", Permission="android.permission.BIND_VPN_SERVICE",
         Exported=true, ForegroundServiceType=ForegroundService.TypeConnectedDevice)]
[IntentFilter(["android.net.VpnService"])]
[MetaData("android.net.VpnService.SUPPORTS_ALWAYS_ON", Value="false")]
public sealed class TestVpn : VpnService
{
    [DllImport("testloop")] private static extern int StartLoop(int fd);
    [DllImport("testloop")] private static extern int EndLoop();
    [DllImport("testloop")] private static extern int CSStart(int fd, uint source, int prefix, int index);
    [DllImport("testloop")] private static extern int CSStats(out ulong up, out ulong down);
    [DllImport("testloop")] private static extern void CSStop();
    private readonly CancellationTokenSource life = new(TimeSpan.FromSeconds(120));
    private int started;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (Interlocked.Exchange(ref started, 1) != 0) return StartCommandResult.NotSticky;
        using var channel = new NotificationChannel("lab","Local test",NotificationImportance.Low);
        ((NotificationManager)GetSystemService(NotificationService)!).CreateNotificationChannel(channel);
        using var builder = new Notification.Builder(this, "lab");
        builder.SetContentTitle("CommShare local test");
        builder.SetSmallIcon(Android.Resource.Drawable.IcDialogInfo);
        StartForeground(2, builder.Build(), ForegroundService.TypeConnectedDevice);
        _ = Execute(intent?.GetIntExtra("lab_index", 0) ?? 0);
        return StartCommandResult.NotSticky;
    }
    public override void OnRevoke() { life.Cancel(); base.OnRevoke(); }
    private async Task Execute(int index)
    {
        string outcome;
        try
        {
            await Task.Run(() => RunTransfer(index, life.Token));
            ResultLog.Report("Waiting for VPN network removal");
            var manager = (ConnectivityManager)GetSystemService(ConnectivityService)!;
            for (int i = 0; manager.GetNetworkCapabilities(manager.ActiveNetwork)?.HasTransport(TransportType.Vpn) == true; i++)
            {
                if (i == 20) throw new TimeoutException();
                await Task.Delay(500, life.Token);
            }
            outcome = index > 1 ? "Path TUN stopped; check client and isolated peer" : "PASS / Android TUN, TCP, UDP, release";
        }
        catch (Exception e) { outcome = "TUN / " + e.GetType().Name + " / " + ResultLog.Last; }
        StopForeground(StopForegroundFlags.Remove);
        StopSelf();
        ResultLog.Report(outcome, false);
    }

    private async Task RunTransfer(int index, CancellationToken token)
    {
        ResultLog.Report("VPN establish");
        using var config = new VpnService.Builder(this);
        config.SetSession("Local self-test");
        config.SetBlocking(false);
        config.SetMtu(1280);
        config.AddAddress("192.0.2.2", 32);
        config.AddAllowedApplication(index > 1 ? "dev.commshare.pathclient" : PackageName!);
        config.AddRoute("198.51.100.18", 32);
        using var device = new VpnDevice(config);
        if (index > 1)
        {
            // No loopback substitution. Exercise the receiver's unchanged
            // native entry points on the emulator-only link 192.168.251.1/24.
            if (CSStart(device.Fd, 0xc0a8fb01, 24, index) != 0) throw new IOException();
            try
            {
                ResultLog.Report("Path TUN ready");
                ulong seen = 0;
                int idle = 0;
                while (true)
                {
                    await Task.Delay(1000, token);
                    if (CSStats(out ulong up, out ulong down) != 1) throw new IOException();
                    if (up + down != seen)
                    {
                        ResultLog.Report($"Path bytes up={up} down={down}");
                        seen = up + down;
                        idle = 0;
                    }
                    if (seen > 0 && ++idle >= 10) break;
                }
            }
            finally { CSStop(); }
            return;
        }
        ResultLog.Report("Starting engine");
        if (StartLoop(device.Fd) != 0) throw new IOException();
        int state;
        try
        {
            await Task.Delay(1500, token);
            var remote = new IPEndPoint(IPAddress.Parse("198.51.100.18"), 8443);
            byte[] input = System.Security.Cryptography.RandomNumberGenerator.GetBytes(8192);
            byte[] output = new byte[input.Length];
            ResultLog.Report("TCP connect");
            using var tcp = new TcpClient(AddressFamily.InterNetwork);
            await tcp.ConnectAsync(remote, token);
            ResultLog.Report("TCP echo");
            await tcp.GetStream().WriteAsync(input, token);
            await tcp.GetStream().ReadExactlyAsync(output, token);
            if (!input.AsSpan().SequenceEqual(output)) throw new IOException();
            ResultLog.Report("TCP 8192 OK, UDP echo");
            using var udp = new UdpClient(AddressFamily.InterNetwork);
            udp.Connect(remote);
            foreach (int n in new[] { 32, 1180, 41 })
            {
                await udp.SendAsync(input.AsMemory(0, n), token);
                var echo = await udp.ReceiveAsync(token);
                if (!echo.RemoteEndPoint.Equals(remote) || !input.AsSpan(0, n).SequenceEqual(echo.Buffer))
                    throw new IOException();
            }
            ResultLog.Report("UDP OK, releasing TUN");
        }
        finally { state = EndLoop(); }
        if (state != 0) throw new IOException();
    }
}
