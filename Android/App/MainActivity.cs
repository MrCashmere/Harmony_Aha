using System.Text;
using Android.App;
using Android.Bluetooth;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Net;
using Android.OS;
using Android.Text;
using Android.Views;
using Android.Widget;
using HwCommShare.Independent;
using Permission = Android.Content.PM.Permission;
using ResourceId = CommShare.Receiver.Resource.Id;

namespace CommShare.Receiver;

[Activity(Name = "dev.commshare.receiver.MainActivity", MainLauncher = true, Exported = true,
    LaunchMode = LaunchMode.SingleTop, Label = "通信共享接收端")]
public sealed class MainActivity : Activity
{
    private const int PermissionRequest = 100, VpnRequest = 101;
    private const string Notifications = "android.permission.POST_NOTIFICATIONS";
    private static string selected = "", label = "";
    private readonly Dictionary<string, string> devices = new();
    private ScanReceiver? scanner;
    private CancellationTokenSource? scan;
    private Action? afterGrant;
    private Action? afterResume;
    private AlertDialog? pin;
    private bool visible;
    private bool pendingVpn;
    private bool Bound => selected != "" && Session.ProfileFor(this, selected).Bound;
    private bool Five => ViewOf<RadioButton>(ResourceId.high).Checked;
    private T ViewOf<T>(int id) where T : View => FindViewById<T>(id)!;

    protected override void OnCreate(Bundle? bundle)
    {
        base.OnCreate(bundle);
        SetContentView(Resource.Layout.main);
        var panel = ViewOf<LinearLayout>(ResourceId.panel);
        int maxWidth = (int)(560 * Resources!.DisplayMetrics!.Density);
        if (Resources.DisplayMetrics.WidthPixels > maxWidth + 40 * Resources.DisplayMetrics.Density)
            panel.LayoutParameters!.Width = maxWidth;
        ViewOf<Button>(ResourceId.choose).Click += (_, _) =>
        {
            if (scanner != null) FinishScan(true);
            else Permissions(true, false, PickDevice);
        };
        ViewOf<Button>(ResourceId.stop).Click += (_, _) => Session.Current?.Stop();
        ViewOf<Button>(ResourceId.connect).Click += (_, _) => Confirm(Bound ? Mode.Share : Mode.Pair);
        ViewOf<Button>(ResourceId.verify).Click += (_, _) => Confirm(Mode.Verify);
        ViewOf<Button>(ResourceId.inspect).Click += (_, _) => Confirm(Mode.Inspect);
        ViewOf<Button>(ResourceId.offline).Click += (_, _) => Session.Launch(this, Mode.Offline, "", false);
        ViewOf<Button>(ResourceId.forget).Click += (_, _) => Forget();
        ViewOf<Button>(ResourceId.help).Click += (_, _) => Info("使用说明与权限",
            "1   可先离线自检，无需 root 或联网。安装配套模块并重启后，点击本机检查，允许创建临时 Wi-Fi 直连组。请勿同时投屏或快传。\n\n" +
            "2   华为手机需运行鸿蒙 5 或更高版本。开启通信共享、移动数据、Wi-Fi 和蓝牙，停留在蓝牙设置页。选择手机，按提示输入六位授权码。\n\n" +
            "3   验证通路只测试手机网络。开始共享还会请求本地 VPN 授权，不能和其他 VPN 同时使用。\n\n" +
            "附近设备权限用于蓝牙和 Wi-Fi 直连。Android 12 及以下可能还需开启定位。授权码不会保存，配对密钥由 Android Keystore 加密保管。\n\n" +
            "本机检查和联网需要 root。测试会用手机提供的 DNS 解析 www.huawei.com，并验证 TLS。共享支持 IPv4 TCP / UDP，IPv6 在本地 VPN 中禁用。\n\n" +
            "CommShare Receiver · 0.1.0-lab\n独立实验项目，与华为无隶属关系。");
    }

    protected override void OnResume()
    {
        base.OnResume();
        visible = true;
        Session.Changed += OnState;
        if (selected == "" && (Build.VERSION.SdkInt < BuildVersionCodes.S || Granted("android.permission.BLUETOOTH_CONNECT")))
        {
            try
            {
                var device = Radio.Adapter(this).BondedDevices?.FirstOrDefault(d =>
                    d.Address is { } a && GoLink.IsDeviceAddress(a) && Session.ProfileFor(this, a).Bound);
                if (device != null) Select(device.Address!, NameOf(device));
            }
            catch (Exception) { }
        }
        Render();
        var pending = afterResume;
        afterResume = null;
        pending?.Invoke();
    }

    protected override void OnPause()
    {
        visible = false;
        Session.Changed -= OnState;
        FinishScan(false);
        pin?.Dismiss();
        pin = null;
        base.OnPause();
    }

    private void OnState() => RunOnUiThread(() => { if (visible) Render(); });

    private void Render()
    {
        var s = Session.State;
        bool bound = Bound, busy = s.Busy, scanning = scanner != null;
        ViewOf<TextView>(ResourceId.headline).Text = scanning ? "正在搜索附近手机" :
            s.Error ? (s.Stage.StartsWith("offline-", StringComparison.Ordinal) ? "离线自检未通过" : "操作未完成") : Wording.Label(s.Stage);
        ViewOf<TextView>(ResourceId.detail).Text = scanning ? "请保持手机蓝牙设置页打开。搜索结束后选择你的手机。" : Wording.Hint(s);
        var code = ViewOf<TextView>(ResourceId.code);
        code.Visibility = s.Error && !scanning ? ViewStates.Visible : ViewStates.Gone;
        code.Text = s.Stage;
        ViewOf<TextView>(ResourceId.phase).Text = s.Stage == "online" ? "Wi-Fi 直连   /   IPv4" : "连接状态";
        ViewOf<ProgressBar>(ResourceId.busy).Visibility = scanning || (busy && s.Stage != "online") ? ViewStates.Visible : ViewStates.Gone;
        ViewOf<TextView>(ResourceId.device).Text = selected == "" ? "尚未选择" : label;
        ViewOf<TextView>(ResourceId.binding).Text = selected == "" ? "鸿蒙 5 及以上" :
            $"{(bound ? "已存配对" : "待配对")}  ·  {selected[^5..]}";
        var choose = ViewOf<Button>(ResourceId.choose);
        choose.Text = scanning ? "结束搜索" : selected == "" ? "选择手机" : "更换手机";
        choose.Enabled = !busy;
        var stopButton = ViewOf<Button>(ResourceId.stop);
        stopButton.Visibility = busy ? ViewStates.Visible : ViewStates.Gone;
        stopButton.Enabled = s.Stage != "stopping";
        stopButton.Text = s.Stage == "online" ? "停止共享" : "取消操作";
        var connect = ViewOf<Button>(ResourceId.connect);
        connect.Text = bound ? "开始共享" : "开始配对";
        Enable(connect, !busy && !scanning && selected != "", "#FFFFFF");
        Enable(ViewOf<Button>(ResourceId.inspect), !busy && !scanning, "#005848");
        Enable(ViewOf<Button>(ResourceId.offline), !busy && !scanning, "#006958");
        Enable(ViewOf<Button>(ResourceId.verify), bound && !busy && !scanning, "#005848");
        ViewOf<RadioButton>(ResourceId.low).Enabled = ViewOf<RadioButton>(ResourceId.high).Enabled = !busy;
        ViewOf<Button>(ResourceId.forget).Visibility = !busy && !scanning && selected != "" &&
            Session.ProfileFor(this, selected).HasLocalData ? ViewStates.Visible : ViewStates.Gone;
        if (s.Stage == "pin" && pin == null && visible) PromptPin();
        if (s.Stage != "pin" && pin != null) { pin.Dismiss(); pin = null; }
    }

    private static void Enable(Button b, bool enabled, string color)
    {
        b.Enabled = enabled;
        b.SetTextColor(Color.ParseColor(enabled ? color : "#647772"));
    }

    private void Confirm(Mode mode)
    {
        var message = mode switch
        {
            Mode.Inspect => "将申请 root 权限并临时创建 Wi-Fi 直连组，验证接口和按 UID 选路。结束后自动清理，不连接手机。部分设备可能暂时断开普通 Wi-Fi。",
            Mode.Pair => "请确认选择的是自己的手机。先按系统蓝牙提示操作，再在手机上同意通信共享，输入本次六位授权码。",
            Mode.Verify => "将申请 root 并连接手机，使用手机流量测试 www.huawei.com 的 DNS 解析和 TLS 握手。测试结束即断开，其他应用不会接入。",
            _ => "将申请 root 并通过手机验证 www.huawei.com 的 DNS 与 TLS。确认系统 VPN 后，应用的 IPv4 TCP 和 UDP 流量将使用手机移动数据。停止或连接中断后恢复系统选路。"
        };
        if (mode != Mode.Pair && HasVpn())
        {
            Info("请先断开现有 VPN", "当前系统正在使用 VPN。请先在系统设置或对应应用中停止，再试一次。");
            return;
        }
        using var dialog = new AlertDialog.Builder(this);
        dialog.SetTitle(mode switch { Mode.Inspect => "本机检查", Mode.Pair => "开始配对", Mode.Verify => "验证通路", _ => "使用手机流量" });
        dialog.SetMessage(message);
        dialog.SetNegativeButton("取消", (_, _) => { });
        dialog.SetPositiveButton("继续", (_, _) => Permissions(mode != Mode.Inspect, mode != Mode.Pair, () =>
        {
            if (mode == Mode.Share && VpnService.Prepare(this) is { } request)
            {
                pendingVpn = true;
                StartActivityForResult(request, VpnRequest);
            }
            else Session.Launch(this, mode, selected, Five);
        }, true));
        dialog.Show();
    }

    private bool HasVpn()
    {
        var cm = (ConnectivityManager)GetSystemService(ConnectivityService)!;
        return cm.GetNetworkCapabilities(cm.ActiveNetwork)?.HasTransport(TransportType.Vpn) == true;
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode != VpnRequest || !pendingVpn) return;
        pendingVpn = false;
        if (resultCode == Result.Ok && Bound && VpnService.Prepare(this) == null)
            Session.Launch(this, Mode.Share, selected, Five);
        else Info("尚未启动", "需要系统 VPN 授权才能接收其他应用的流量。");
    }

    private bool Granted(string permission) => CheckSelfPermission(permission) == Permission.Granted;

    private void Permissions(bool bluetooth, bool wifi, Action next, bool notify = false)
    {
        var names = new List<string>();
        if (bluetooth && Build.VERSION.SdkInt >= BuildVersionCodes.S)
            names.AddRange(["android.permission.BLUETOOTH_CONNECT", "android.permission.BLUETOOTH_SCAN"]);
        if (Build.VERSION.SdkInt < BuildVersionCodes.Tiramisu)
            names.AddRange(["android.permission.ACCESS_COARSE_LOCATION", "android.permission.ACCESS_FINE_LOCATION"]);
        else
        {
            if (wifi) names.Add("android.permission.NEARBY_WIFI_DEVICES");
            if (notify) names.Add(Notifications);
        }
        string[] missing = names.Where(p => !Granted(p)).ToArray();
        if (missing.Length == 0) { next(); return; }
        afterGrant = next;
        RequestPermissions(missing, PermissionRequest);
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode != PermissionRequest) return;
        var next = afterGrant;
        afterGrant = null;
        if (permissions.Length != 0 && permissions.Where(p => p != Notifications).All(Granted))
        {
            if (visible) next?.Invoke();
            else afterResume = next;
        }
        else Info("权限未授予", "请在应用设置中允许附近设备。Android 12 及以下还需要定位权限。");
    }

    private static string NameOf(BluetoothDevice d)
    {
        var name = new string((d.Name ?? "").Where(c => !char.IsControl(c) && c is not (>= '\u202a' and <= '\u202e')).Take(40).ToArray());
        return string.IsNullOrWhiteSpace(name) ? "蓝牙设备" : name.Trim();
    }

    private void PickDevice()
    {
        try
        {
            var adapter = Radio.Adapter(this);
            if (!adapter.IsEnabled) { Info("蓝牙未开启", "请在系统设置中开启蓝牙。"); return; }
            devices.Clear();
            if (adapter.BondedDevices is { } paired)
                foreach (var d in paired) Remember(d);
            if (devices.Count == 0) StartScan();
            else DeviceList();
        }
        catch (Exception) { Info("蓝牙不可用", "请检查本机蓝牙开关和附近设备权限。"); }
    }

    private void Remember(BluetoothDevice device)
    {
        if (device.Address is { } addr && GoLink.IsDeviceAddress(addr))
            devices[addr] = NameOf(device);
    }

    private void DeviceList()
    {
        if (!visible) return;
        using var dialog = new AlertDialog.Builder(this);
        var choices = devices.OrderBy(x => x.Value).ToList();
        dialog.SetTitle(devices.Count == 0 ? "未发现手机" : "选择自己的手机");
        if (choices.Count > 0)
            dialog.SetItems(choices.Select(pair => $"{pair.Value}   ·   {pair.Key[^5..]}").ToArray(),
                (_, e) => Select(choices[e.Which].Key, choices[e.Which].Value));
        else dialog.SetMessage("请保持华为手机蓝牙设置页打开，也可以输入手机蓝牙地址。");
        dialog.SetPositiveButton("搜索附近", (_, _) => StartScan());
        dialog.SetNeutralButton("输入地址", (_, _) => Manual());
        dialog.SetNegativeButton("取消", (_, _) => { });
        dialog.Show();
    }

    private void Select(string mac, string name)
    {
        if (selected != mac) Session.ResetIdle();
        selected = mac;
        label = name;
        Render();
    }

    private void Manual()
    {
        using var dialog = new AlertDialog.Builder(this);
        var input = new EditText(this) { Hint = "AA:BB:CC:DD:EE:FF", SaveEnabled = false };
        input.SetSingleLine(true);
        dialog.SetTitle("手机的经典蓝牙地址");
        dialog.SetView(input);
        dialog.SetPositiveButton("选择", (_, _) =>
        {
            string mac = (input.Text ?? "").Trim().ToUpperInvariant();
            if (GoLink.IsDeviceAddress(mac)) Select(mac, "手动选择的手机");
            else Info("地址格式不正确", "请输入六组十六进制数字，用英文冒号分隔。");
        });
        dialog.SetNegativeButton("取消", (_, _) => { });
        dialog.Show();
    }

    private async void StartScan()
    {
        if (scanner != null || Session.State.Busy) return;
        using var timeout = new CancellationTokenSource();
        try
        {
            scan = timeout;
            var adapter = Radio.Adapter(this);
            scanner = new ScanReceiver(this);
            using var filter = new IntentFilter(BluetoothDevice.ActionFound);
            filter.AddAction(BluetoothAdapter.ActionDiscoveryFinished);
            if (OperatingSystem.IsAndroidVersionAtLeast(33))
                RegisterReceiver(scanner, filter, ReceiverFlags.Exported);
            else RegisterReceiver(scanner, filter);
            Render();
            if (!adapter.IsDiscovering && !adapter.StartDiscovery()) { FinishScan(true); return; }
            await Task.Delay(16000, timeout.Token);
            FinishScan(true);
        }
        catch (System.OperationCanceledException) { }
        catch (Exception) { FinishScan(true); }
    }

    private void FinishScan(bool choose)
    {
        var finished = scanner;
        if (finished == null) return;
        // A discovery-finished broadcast can still be on the Java stack.
        // Invalidate it now and let Android drop the peer after delivery.
        scanner = null;
        scan?.Cancel(); scan = null;
        try { UnregisterReceiver(finished); } catch (Exception) { }
        try { var a = Radio.Adapter(this); if (a.IsDiscovering) a.CancelDiscovery(); } catch (Exception) { }
        if (visible) Render();
        if (choose) DeviceList();
    }

    private sealed class ScanReceiver(MainActivity host) : BroadcastReceiver
    {
        public override void OnReceive(Context? context, Intent? intent)
        {
            if (!ReferenceEquals(host.scanner, this)) return;
            if (intent?.Action == BluetoothAdapter.ActionDiscoveryFinished) { host.FinishScan(true); return; }
            if (intent?.Action != BluetoothDevice.ActionFound) return;
            try
            {
                var value = OperatingSystem.IsAndroidVersionAtLeast(33)
                    ? intent.GetParcelableExtra(BluetoothDevice.ExtraDevice, Java.Lang.Class.FromType(typeof(BluetoothDevice)))
                    : intent.GetParcelableExtra(BluetoothDevice.ExtraDevice) as Java.Lang.Object;
                if (value is BluetoothDevice device) host.Remember(device);
            }
            catch (Exception) { /* Ignore malformed or incomplete broadcasts. */ }
        }
    }

    private void PromptPin()
    {
        var job = Session.Current;
        if (job == null) return;
        using var dialog = new AlertDialog.Builder(this);
        var input = new EditText(this)
        {
            InputType = InputTypes.ClassNumber | InputTypes.NumberVariationPassword,
            Hint = "六位数字", SaveEnabled = false, ImportantForAutofill = ImportantForAutofill.No
        };
        input.SetFilters([new InputFilterLengthFilter(6)]);
        dialog.SetTitle("输入授权码");
        dialog.SetMessage("请输入手机上当前显示的六位授权码。");
        dialog.SetCancelable(false);
        dialog.SetView(input);
        dialog.SetNegativeButton("取消配对", (_, _) => job.Stop());
        dialog.SetPositiveButton("确认", (_, _) => { });
        pin = dialog.Create()!;
        pin.Window?.AddFlags(WindowManagerFlags.Secure);
        pin.Show();
        var send = pin.GetButton((int)DialogButtonType.Positive)!;
        send.Enabled = false;
        input.TextChanged += (_, _) => send.Enabled = input.Text is { Length:6 } value && value.All(char.IsAsciiDigit);
        send.Click += (_, _) =>
        {
            byte[] digits = Encoding.ASCII.GetBytes(input.Text ?? "");
            input.Text = "";
            if (job.Submit(digits)) pin?.Dismiss();
        };
        input.RequestFocus();
        pin.Window?.SetSoftInputMode(SoftInput.StateAlwaysVisible);
    }

    private void Forget()
    {
        using var dialog = new AlertDialog.Builder(this);
        dialog.SetTitle("删除本机配对记录？");
        dialog.SetMessage("下次连接需要重新配对。此操作不会修改手机端的可信设备列表。");
        dialog.SetNegativeButton("取消", (_, _) => { });
        dialog.SetPositiveButton("删除", (_, _) =>
        {
            if (Session.State.Busy) return;
            try
            {
                Session.ProfileFor(this, selected).Forget();
                new KeyVault(selected).Delete();
                Session.ResetIdle();
                Render();
            }
            catch (Exception) { Info("删除未完成", "系统无法删除本机配对记录。"); }
        });
        dialog.Show();
    }

    private void Info(string title, string message)
    {
        using var dialog = new AlertDialog.Builder(this);
        dialog.SetTitle(title);
        dialog.SetMessage(message);
        dialog.SetPositiveButton("知道了", (_, _) => { });
        dialog.Show();
    }
}
