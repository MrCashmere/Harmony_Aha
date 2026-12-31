using System.Diagnostics;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Platform.Storage;

namespace CommShare.Mac.App;

internal sealed partial class MainWindow
{
    private async Task ReadLogin(int setting = -1)
    {
        if (loginBusy)
            return;
        loginBusy = true;
        try
        {
            loginStatus = OperatingSystem.IsMacOS() ? await Task.Run(() => MacStation.cs_login(setting)) : 3;
        }
        catch { loginStatus = -1; }
        finally { loginBusy = false; }
        if (page == Panel.Preferences)
            Redraw();
    }
    private void SettingsPage()
    {
        content.Children.Add(Text("设置", 21, Ink, true));
        if (model.State.Phase == Phase.Failed && model.Previous is Operation.Save or Operation.Forget)
        {
            string action = model.Previous == Operation.Save ? "未能保存自动连接设置。" : "未能确认配对记录已删除。";
            var message = Text(action + Words.Failure(model.State), 13, Danger);
            message.Margin = new Thickness(0, 0, 14, 0);
            content.Children.Add(message);
        }
        var auto = new ToggleSwitch
        {
            IsChecked = model.Saved?.Automatic == true,
            OnContent = "",
            OffContent = "",
            MinWidth = 0,
            IsEnabled = model.Saved != null && !model.Busy,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(auto, "无网时自动连接");
        AutomationProperties.SetAutomationId(auto, "automatic");
        auto.Click += (_, _) => model.SetAutomatic(auto.IsChecked == true);
        var login = new ToggleSwitch
        {
            IsChecked = loginStatus is 1 or 2,
            OnContent = "",
            OffContent = "",
            MinWidth = 0,
            IsEnabled = !loginBusy && loginStatus != -2 && !model.Busy,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(login, "登录后自动打开");
        AutomationProperties.SetAutomationId(login, "login");
        login.Click += (_, _) => { login.IsEnabled = false; _ = ReadLogin(login.IsChecked == true ? 1 : 0); };
        string loginTip = loginStatus switch
        {
            2 => "请在“系统设置 → 通用 → 登录项与扩展”中批准。",
            -1 or 3 => "请将应用移到“应用程序”文件夹，也可在系统“登录项”中手动添加。",
            _ => "登录这台 Mac 后启动 CommShare。"
        };
        string autoTip = model.Saved == null ? "配对后可用。" : model.AutoPaused ? "已暂停。手动开始共享或重新打开此选项即可恢复。" :
            "仅当 Mac 未连接 Wi‑Fi 且没有 IPv4 出口时尝试。需要授权时请手动连接。";
        content.Children.Add(Card(Stack(11,
            Columns("*,Auto", Stack(4, Text("无网时自动连接", 15, Ink, true), Text(autoTip, 13, Muted)), auto),
            Rule(), Columns("*,Auto", Stack(4, Text("登录后自动打开", 15, Ink, true), Text(loginTip, 13, Muted)), login))));
        content.Children.Add(Card(Stack(9,
            Text("系统权限", 15, Ink, true),
            Text("蓝牙用于配对，定位用于识别 Wi‑Fi，本地网络用于访问手机。", 13, Muted),
            Text("若手机无法回连，在“系统设置 → 网络 → 防火墙 → 选项”中允许 CommShare 接收入站连接。无需关闭防火墙。", 13, Muted),
            Row(4, Flat("蓝牙", "bluetooth-pref", () => OpenSettings("Bluetooth")),
                Flat("定位服务", "location-pref", () => OpenSettings("LocationServices")),
                Flat("本地网络", "network-pref", () => OpenSettings("LocalNetwork")),
                Flat("登录项", "login-pref", () => OpenSettings("LoginItems"))))));
        if (model.Saved != null || model.State.Fault == Fault.BadProfile)
        {
            var saved = Stack(3, Text(model.Saved?.Device.Name ?? "本机配对记录", 15, Ink, true), Text("配对记录保存在登录钥匙串中。", 13, Muted));
            content.Children.Add(Card(Columns("*,Auto", saved, Button("忘记手机", "forget", () => Navigate(Panel.Forget), "danger", !model.Busy))));
        }
        if (model.Busy)
            content.Children.Add(Text("当前操作结束后可以更改设置。", 13, Muted));
    }
    private void OpenSettings(string type)
    {
        if (!OperatingSystem.IsMacOS())
            return;
        string url = type == "LoginItems" ? "x-apple.systempreferences:com.apple.LoginItems-Settings.extension" :
            "x-apple.systempreferences:com.apple.preference.security?Privacy_" + type;
        try
        {
            Process.Start(new ProcessStartInfo("/usr/bin/open") { UseShellExecute = false, ArgumentList = { url } })?.Dispose();
        }
        catch { notice = "请在系统设置中手动打开对应项目。"; Redraw(); }
    }
    private void ForgetPage()
    {
        content.Children.Add(Text("忘记这部手机？", 21, Ink, true));
        content.Children.Add(Card(Stack(12, Text(model.Saved?.Device.Name ?? "配对记录", 17, Ink, true),
            Text("这会删除 CommShare 在此 Mac 钥匙串中的配对记录，并关闭自动连接。再次使用需要重新配对。", 14, Muted),
            Text("此操作不会移除 macOS 系统蓝牙配对，也不会删除手机端的设备记录。", 14, Muted))));
        ShowActions(Button("取消", "cancel-forget", () => Navigate(Panel.Preferences)), Button("确认忘记", "confirm-forget", () =>
        {
            Navigate(Panel.Home);
            model.Forget();
        }, "danger", !model.Busy));
    }
    private void HelpPage()
    {
        content.Children.Add(Text("使用帮助", 21, Ink, true));
        content.Children.Add(Card(Stack(13,
            Description("1", "准备手机", "在手机设置中启用通信共享、WLAN、蓝牙及移动数据。关闭个人热点和占用直连的投屏任务。"),
            Description("2", "确认配对", "在 Mac 上搜索手机，或点“系统已配对设备”跳过搜索。选中手机后，仍需在手机确认并输入六位应用配对码。"),
            Description("3", "开始共享", "首次使用时允许蓝牙、定位、本地网络和入站连接。连接手机后，Mac 会暂时离开原 Wi‑Fi。"),
            Description("4", "等待手机回连超时", "保持手机解锁，确认通信共享已开启。可在连接前开启“用蓝牙发起共享”，再选“先授权再连接”。若仍超时，请在连接停止后导出诊断。"),
            Description("5", "停止与恢复", "从主窗口或菜单栏停止共享。程序会尝试恢复之前的网络，并保留你手动切换的新网络。"))));
        content.Children.Add(Card(Stack(6, Text("支持范围", 15, Ink, true),
            Text("适用于 Apple Silicon 和 macOS 15 或更新版本。需要手机允许普通 Wi‑Fi 客户端加入临时直连网络。系统版本与机型会影响兼容性。", 13, Muted),
            Text("上网验证会访问百度、Apple 或 Microsoft 中的两个站点。验证范围为默认 IPv4 连接，不涵盖代理或 IPv6。", 13, Muted))));
        ShowActions(Flat("查看诊断", "help-log", () => Navigate(Panel.Journal)), Button("系统权限", "help-pref", () => Navigate(Panel.Preferences)));
    }
    private void JournalPage()
    {
        content.Children.Add(Columns("*,Auto", Stack(3, Text("连接诊断", 21, Ink, true),
            Text(PanelModel.ClientName + "  ·  最近 96 条记录", 13, Muted)), Button("导出诊断", "export", () => _ = ExportAsync())));
        var log = Stack(11);
        foreach (var stamp in model.Events.Reverse())
        {
            Phase phase = Enum.Parse<Phase>(stamp.Phase);
            string label = stamp.Fault ?? stamp.Auth?.Step.ToString() ?? stamp.Phase;
            if (stamp.Address is AddressDetails detail)
                label += $"  ·  {detail.ElapsedMs} ms";
            if (stamp.Channel is ChannelDetails channel)
                label = (stamp.Fault ?? channel.Step.ToString()) + "\n" + Words.ChannelLabel(channel);
            if (stamp.Route is RouteDetails route)
                label += "\n" + Words.RouteLabel(route);
            if (stamp.Result != null)
                label += "  " + stamp.Result;
            if (stamp.NativeCode != null)
                label += "  ·  " + stamp.NativeCode;
            log.Children.Add(Columns("74,*,1.2*", Text(stamp.Utc.ToLocalTime().ToString("HH:mm:ss"), 12, Muted),
                Text(stamp.Auth is AuthDetails auth ? Words.AuthTitle(auth) :
                    stamp.Channel is ChannelDetails channelStep ? Words.ChannelTitle(channelStep) : Words.Step(phase), 13, Ink),
                Text(label + Words.AuthVersion(stamp.Auth), 12, stamp.Fault == null ? Muted : Danger)));
        }
        if (log.Children.Count == 0)
            log.Children.Add(Text("还没有操作记录。", 14, Muted));
        content.Children.Add(Card(new ScrollViewer { Content = log, MaxHeight = 266, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled }));
        content.Children.Add(Text("诊断包含连接步骤、耗时、通道类型、路由检查结果和错误编号。不会导出设备名、地址、端口、网络名称、配对码或密钥。", 13, Muted));
    }
    private async Task ExportAsync()
    {
        try
        {
            var file = await StorageProvider.SaveFilePickerAsync(new()
            {
                Title = "导出诊断记录",
                SuggestedFileName = "CommShare-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".json",
                DefaultExtension = "json",
                FileTypeChoices = [new("JSON") { Patterns = ["*.json"] }]
            });
            if (file == null)
                return;
            await using var stream = await file.OpenWriteAsync();
            if (stream.CanSeek)
                stream.SetLength(0);
            await stream.WriteAsync(Encoding.UTF8.GetBytes(model.Diagnostics()));
            await stream.FlushAsync();
            notice = "诊断记录已保存。";
        }
        catch { notice = "未能写入文件，请选择其他保存位置。"; }
        if (page == Panel.Journal)
            Redraw();
    }
}
