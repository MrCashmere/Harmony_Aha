using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;

namespace CommShare.Mac.App;

internal sealed partial class MainWindow : Window
{
    private enum Panel
    {
        Home, Confirm, Preferences, Help, Journal, Forget
    }
    private readonly PanelModel model;
    private readonly Action quit;
    private readonly Bitmap logo;
    private Panel page;
    private readonly StackPanel content = new() { Spacing = 17 };
    private readonly ScrollViewer scroll;
    private readonly Border top = new(), actions = new(), bottom = new();
    private TextBlock? received, sent, elapsed;
    private TextBox? pin;
    private string? notice;
    private int loginStatus = -2;
    private bool loginBusy;
    private bool Dark => ActualThemeVariant == ThemeVariant.Dark;
    private IBrush ColorOf(string light, string dark) => Brush.Parse(Dark ? dark : light);
    private IBrush PageColor => ColorOf("#F5F7FB", "#14171D");
    private IBrush Surface => ColorOf("#FFFFFF", "#20242B");
    private IBrush Ink => ColorOf("#14213A", "#EEF3FE");
    private IBrush Muted => ColorOf("#56657E", "#B1BDD0");
    private IBrush Accent => ColorOf("#135ED2", "#85B8FF");
    private IBrush Soft => ColorOf("#EAF2FF", "#213656");
    private IBrush Line => ColorOf("#E0E6F0", "#303947");
    private IBrush Danger => ColorOf("#BD392E", "#FFA49C");
    private IBrush Good => ColorOf("#007D64", "#67DFC3");
    private static readonly FontFamily SystemFont = OperatingSystem.IsMacOS() ? new("PingFang SC, Helvetica Neue") : new("Noto Sans CJK SC, DejaVu Sans");

    internal MainWindow(PanelModel model, Action quit)
    {
        this.model = model;
        this.quit = quit;
        Title = "CommShare";
        Width = 684;
        Height = 660;
        MinWidth = 575;
        MinHeight = 605;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = SystemFont;
        using var stream = AssetLoader.Open(new Uri("avares://CommShareMac/Assets/Mark.png"));
        logo = new Bitmap(stream);
        Icon = DesktopApp.Icon("Mark");
        var root = new Grid { RowDefinitions = new("Auto,*,Auto,Auto"), Margin = new(27, 20, 27, 12) };
        scroll = new ScrollViewer
        {
            Content = content,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new(0, 0, 0, 6)
        };
        Grid.SetRow(scroll, 1);
        Grid.SetRow(actions, 2);
        Grid.SetRow(bottom, 3);
        root.Children.Add(top);
        root.Children.Add(scroll);
        root.Children.Add(actions);
        root.Children.Add(bottom);
        Content = root;
        model.Changed += Redraw;
        model.RatesChanged += Rates;
        ActualThemeVariantChanged += (_, _) => Redraw();
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && page != Panel.Home)
            {
                Navigate(Panel.Home);
                e.Handled = true;
            }
            if (e.Key == Key.OemComma && e.KeyModifiers.HasFlag(KeyModifiers.Meta))
            {
                Navigate(Panel.Preferences);
                e.Handled = true;
            }
        };
        Closed += (_, _) => { model.Changed -= Redraw; model.RatesChanged -= Rates; logo.Dispose(); };
        Redraw();
    }
    private TextBlock Text(string text, double size = 14, IBrush? color = null, bool bold = false)
        => new()
        {
            Text = text,
            FontFamily = SystemFont,
            FontSize = size,
            Foreground = color ?? Ink,
            FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = Math.Round(size * 1.52),
            VerticalAlignment = VerticalAlignment.Center
        };
    private static StackPanel Stack(double gap, params Control[] children)
    {
        var panel = new StackPanel { Spacing = gap };
        foreach (var c in children)
            panel.Children.Add(c);
        return panel;
    }
    private static StackPanel Row(double gap, params Control[] children)
    {
        var p = Stack(gap, children);
        p.Orientation = Orientation.Horizontal;
        p.VerticalAlignment = VerticalAlignment.Center;
        return p;
    }
    private static Grid Columns(string widths, params Control[] children)
    {
        var grid = new Grid { ColumnDefinitions = new(widths) };
        for (int i = 0; i < children.Length; i++)
        {
            Grid.SetColumn(children[i], i);
            grid.Children.Add(children[i]);
        }
        return grid;
    }
    private Border Card(Control child, double padding = 19) => new()
    {
        Background = Surface,
        Child = child,
        BorderBrush = Line,
        BorderThickness = new(1),
        CornerRadius = new(17),
        Padding = new(padding)
    };
    private Border Pill(string title, IBrush? bg = null, IBrush? color = null)
        => new()
        {
            Background = bg ?? Soft,
            CornerRadius = new(12),
            Padding = new(10, 3),
            Child = Text(title, 12, color ?? Accent, true),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center
        };
    private Button Button(string label, string id, Action click, string kind = "", bool enabled = true)
    {
        var b = new Button { Content = label, IsEnabled = enabled };
        if (kind.Length > 0)
            b.Classes.Add(kind);
        if (kind == "flat")
            b.Foreground = Accent;
        if (kind == "")
        {
            b.Foreground = Ink;
            b.Background = ColorOf("#E6EBF3", "#303946");
        }
        if (kind == "danger")
        {
            b.Foreground = Danger;
            b.Background = ColorOf("#FFEEEA", "#482C2B");
        }
        AutomationProperties.SetAutomationId(b, id);
        AutomationProperties.SetName(b, label);
        b.Click += (_, _) => click();
        return b;
    }
    private Button Primary(string label, string id, Action click, bool enabled = true) => Button(label, id, click, "main", enabled);
    private Button Flat(string label, string id, Action click) => Button(label, id, click, "flat");
    private Border Rule() => new() { Height = 1, Background = Line };
    private Border Badge(string value, bool done = false, bool idle = false)
    {
        var number = Text(value, 13, idle ? Muted : done ? Good : Accent, true);
        number.HorizontalAlignment = HorizontalAlignment.Center;
        return new()
        {
            Width = 28,
            Height = 28,
            CornerRadius = new(14),
            VerticalAlignment = VerticalAlignment.Center,
            Background = idle ? PageColor : done ? ColorOf("#DDF6EE", "#14463B") : Soft,
            Child = number
        };
    }
    private Grid Description(string number, string title, string body)
    {
        var badge = Badge(number);
        badge.VerticalAlignment = VerticalAlignment.Top;
        return Columns("40,*", badge, Stack(2, Text(title, 14, Ink, true), Text(body, 13, Muted)));
    }
    private Border Hero(string title, string explanation, bool connected = false, bool alert = false)
    {
        var tag = alert ? "需要处理" : connected ? "上网已验证" : model.Running switch
        {
            Operation.Pair => "设备配对",
            Operation.Search => "蓝牙搜索",
            Operation.Share => "正在连接",
            _ => model.Saved != null ? "已配对" : "首次连接"
        };
        var status = Pill(tag, ColorOf("#FFFFFF", "#1A2941"), alert ? Danger : connected ? Good : Accent);
        var text = Stack(8, status, Text(title, 23, Ink, true), Text(explanation, 14, Muted));
        text.VerticalAlignment = VerticalAlignment.Center;
        var art = new Viewbox
        {
            Child = new LinkArt(Dark, connected, alert) { Width = 228, Height = 132 },
            MaxWidth = 221,
            Height = 138,
            Stretch = Stretch.Uniform,
            Margin = new(10, 0, 0, 0)
        };
        var card = Card(Columns("1.55*,1*", text, art), 22);
        card.Background = alert ? ColorOf("#FFF1E7", "#382B24") : connected ? ColorOf("#E3F7F3", "#172E30") : ColorOf("#EAF2FF", "#1A2D47");
        card.BorderBrush = alert ? ColorOf("#F5DECE", "#564135") : connected ? ColorOf("#CFEBE2", "#284742") : ColorOf("#D6E6FF", "#263E5F");
        card.MinHeight = 184;
        return card;
    }
    private void Navigate(Panel next)
    {
        page = next;
        notice = null;
        model.Modal = next != Panel.Home;
        scroll.Offset = default;
        Redraw();
        if (page == Panel.Preferences && loginStatus == -2)
            _ = ReadLogin();
    }
    internal void ConfirmConnection()
    {
        if (model.Saved != null && !model.Busy)
            Navigate(Panel.Confirm);
    }
    private void Redraw()
    {
        if (model.PinAllowed && page != Panel.Journal && page != Panel.Help)
            page = Panel.Home;
        model.Modal = page != Panel.Home;
        Background = PageColor;
        Foreground = Ink;
        if (pin != null)
            pin.Text = "";
        pin = null;
        received = sent = elapsed = null;
        var brand = Row(10, new Image { Source = logo, Width = 45, Height = 45 }, Stack(0, Text("通信共享", 19, Ink, true), Text("CommShare  ·  Mac", 11, Muted)));
        var nav = page == Panel.Home ? Row(3, Flat("使用帮助", "help", () => Navigate(Panel.Help)), Flat("设置", "settings", () => Navigate(Panel.Preferences)))
            : Row(4, Flat("返回主界面", "home", () => Navigate(Panel.Home)));
        top.Child = Columns("*,Auto", brand, nav);
        top.Margin = new(0, 0, 0, 20);
        string foot = model.Live ? "共享在后台持续运行" : model.AutoPaused ? "自动连接已暂停" :
            model.Saved?.Automatic == true ? "无网自动连接已开启" : "关闭窗口后保留菜单栏图标";
        bottom.Child = Stack(7, Rule(), Columns("*,Auto", Text(foot, 12, Muted),
            Row(2, Flat("诊断", "journal", () => Navigate(Panel.Journal)), Flat("退出", "quit", quit))));
        bottom.Margin = new(0, 10, 0, 0);
        content.Children.Clear();
        actions.Child = null;
        switch (page)
        {
            case Panel.Confirm:
                ConfirmPage();
                break;
            case Panel.Preferences:
                SettingsPage();
                break;
            case Panel.Help:
                HelpPage();
                break;
            case Panel.Journal:
                JournalPage();
                break;
            case Panel.Forget:
                ForgetPage();
                break;
            default:
                HomePage();
                break;
        }
        if (notice != null)
            content.Children.Add(Text(notice, 13, Muted));
    }
    private void ShowActions(params Control[] actions)
    {
        var group = Row(10, actions);
        group.HorizontalAlignment = HorizontalAlignment.Right;
        group.Margin = new(0, 7, 0, 3);
        this.actions.Child = group;
    }
    private void HomePage()
    {
        var p = model.State;
        if (model.Canceling || p.Phase == Phase.Restoring)
        {
            content.Children.Add(Hero(model.Running == Operation.Share ? "正在停止共享" : "正在取消操作",
                model.Running == Operation.Share ? "正在关闭手机会话并检查本机网络配置。请稍候。" : "正在释放蓝牙连接，请稍候。"));
            content.Children.Add(new ProgressBar { IsIndeterminate = true, Height = 4 });
            return;
        }
        if (p.Phase == Phase.Failed)
        {
            FailurePage();
            return;
        }
        if (model.Live)
        {
            LivePage();
            return;
        }
        if (model.Running == Operation.Pair || model.Running == Operation.Share)
        {
            WorkingPage();
            return;
        }
        if (model.Busy && model.Running != Operation.Search)
        {
            content.Children.Add(Hero("正在准备通信共享", Words.Summary(Phase.Loading)));
            content.Children.Add(new ProgressBar { IsIndeterminate = true, Height = 4 });
            return;
        }
        if (model.Searched)
        {
            SearchPage();
            return;
        }
        if (model.Saved is SavedPhone saved)
        {
            content.Children.Add(Hero("连接手机网络", "通过已配对手机使用移动数据。连接期间，Mac 会临时切换 Wi‑Fi。"));
            content.Children.Add(Card(Stack(16, Columns("*,Auto", Stack(3, Text(saved.Device.Name, 17, Ink, true),
                Text("蓝牙地址尾号  " + saved.Device.Address[^5..], 13, Muted)), Pill("已配对")),
                Rule(), Text("请打开手机上的 WLAN、蓝牙、移动数据和“通信共享”。个人热点可以保持关闭。", 14, Muted),
                Columns("*,Auto", Text(model.AutoPaused ? "自动连接已暂停，手动连接可恢复。" : saved.Automatic ? "无网时自动连接" : "仅在手动连接时使用手机流量", 12, Muted),
                    Primary("开始共享", "connect", ConfirmConnection)))));
            return;
        }
        content.Children.Add(Hero("连接你的华为手机", "在 Mac 上使用手机的移动数据，无需开启个人热点。"));
        content.Children.Add(Card(Stack(14, Description("1", "打开手机上的通信共享", "在设置中搜索“通信共享”，同时打开蓝牙、WLAN 和移动数据。"),
            Rule(), Description("2", "保持手机可被发现", "解锁手机，打开蓝牙设置页，并将手机放在 Mac 附近。"),
            Rule(), Description("3", "确认配对", "在下方搜索并选择手机，确认请求后输入手机显示的六位配对码。"))));
        content.Children.Add(Columns("*,Auto", Text("首次搜索时，请允许蓝牙访问。", 13, Muted), Primary("搜索附近手机", "search", model.Search)));
    }
    private void SearchPage()
    {
        var scanning = model.Running == Operation.Search;
        content.Children.Add(Columns("*,Auto", Stack(4, Text(scanning ? "正在搜索附近的手机" : "选择要配对的手机", 20, Ink, true),
            Text("请保持手机蓝牙设置页打开。设备名称相同时，请核对地址尾号。", 13, Muted)),
            scanning ? Button("停止搜索", "stop-scan", model.Stop) : Button("重新搜索", "rescan", model.Search)));
        if (scanning)
            content.Children.Add(new ProgressBar { IsIndeterminate = true, Height = 3 });
        var list = Stack(6);
        foreach (var d in model.Phones)
        {
            bool chosen = model.Selected?.Address == d.Address;
            var row = Button(d.Display, "device-" + list.Children.Count, () => model.Select(d), "row");
            row.Content = Columns("*,Auto", Stack(2, Text(d.Name, 15, Ink, true), Text((d.SystemPaired ? "系统已配对   ·   " : "") + "蓝牙地址尾号  " + d.Address[^5..], 12, Muted)),
                chosen ? Pill("已选择", Surface, Accent) : Text("选择", 13, Accent));
            row.Background = chosen ? Soft : PageColor;
            list.Children.Add(row);
        }
        if (list.Children.Count == 0)
        {
            list.Children.Add(Stack(8, Text(scanning ? "正在等待设备回应…" : "没有找到附近的手机", 16, Ink, true),
                Text(scanning ? "扫描可能需要几秒钟。" : "先确认 Mac 和手机都已打开蓝牙。也可以先在系统蓝牙设置中配对，再重新搜索。", 14, Muted)));
        }
        content.Children.Add(Card(new ScrollViewer { Content = list, MaxHeight = 320, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled }, 12));
        if (!scanning)
            ShowActions(Primary("开始配对", "pair", model.Pair, model.Selected != null));
        else
            content.Children.Add(Text("可先选中手机，等待搜索结束或点“停止搜索”后开始配对。", 13, Muted));
    }
    private void WorkingPage()
    {
        Phase phase = model.State.Phase;
        content.Children.Add(Hero(Words.Step(phase), Words.Summary(phase)));
        if (phase == Phase.EnterPin)
        {
            var field = new TextBox
            {
                MaxLength = 6,
                PasswordChar = '●',
                IsUndoEnabled = false,
                Watermark = "六位数字",
                FontSize = 21,
                Width = 220,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            pin = field;
            AutomationProperties.SetAutomationId(field, "pin");
            AutomationProperties.SetName(field, "手机配对码");
            void Submit()
            {
                if (model.Enter(field.Text))
                    field.Text = "";
            }
            var submit = Primary("确认配对", "submit-pin", Submit, false);
            field.TextChanged += (_, _) => submit.IsEnabled = model.PinAllowed && field.Text is { Length: 6 } v && v.All(char.IsAsciiDigit);
            field.KeyDown += (_, e) => { if (e.Key == Key.Enter && submit.IsEnabled) { Submit(); e.Handled = true; } };
            content.Children.Add(Card(Stack(14, Text(model.Selected?.Name ?? "手机", 16, Ink, true),
                Columns("*,Auto", field, submit), Text("请在配对码过期前确认。超时后需要重新发起配对。", 13, Muted))));
            Dispatcher.UIThread.Post(() => { if (pin == field) field.Focus(); }, DispatcherPriority.Input);
        }
        else if (model.Running == Operation.Share)
        {
            int current = (int)phase switch
            {
                <= (int)Phase.Authenticate => 0,
                <= (int)Phase.LinkAuthentication => 1,
                <= (int)Phase.AuthorizeRoute => 2,
                _ => 3
            };
            string[] steps = ["蓝牙身份验证", "加入临时 Wi‑Fi", "手机授权移动数据", "验证上网连接"];
            var stack = Stack(12);
            for (int i = 0; i < 4; i++)
            {
                stack.Children.Add(Columns("42,*,Auto", Badge((i + 1).ToString(), i < current, i > current), Text(steps[i], 14, i > current ? Muted : Ink, i == current),
                    Text(i < current ? "已完成" : i == current ? "进行中" : "等待", 13, i < current ? Good : i == current ? Accent : Muted)));
            }
            content.Children.Add(Card(stack));
        }
        else
        {
            content.Children.Add(Card(Stack(14, Text(model.Selected?.Name ?? "手机", 16, Ink, true), new ProgressBar { IsIndeterminate = true, Height = 4 })));
        }
        ShowActions(Button("取消", "cancel", model.Stop));
    }
    private void ConfirmPage()
    {
        content.Children.Add(Hero("切换到手机网络？", "将连接到 " + (model.Saved?.Device.Name ?? "已配对手机") + " 创建的临时 Wi‑Fi。"));
        content.Children.Add(Card(Stack(13,
            Description("1", "当前 Wi‑Fi 会暂时断开", "请先保存依赖当前网络的工作。停止共享后会尝试恢复原网络。"),
            Description("2", "允许必要的系统权限", "定位权限用于核对 Wi‑Fi。本地网络权限用于与手机通信。临时配置可能需要管理员确认。"),
            Description("3", "会消耗手机流量", "连接后会访问少量站点验证上网。使用 VPN 或代理时，部分应用可能走其他网络。"))));
        ShowActions(Button("取消", "back", () => Navigate(Panel.Home)), Primary("连接手机", "confirm-connect", () =>
        {
            Navigate(Panel.Home);
            model.Share();
        }));
    }
    private void LivePage()
    {
        bool online = model.State.Phase == Phase.Online;
        content.Children.Add(Hero(Words.Step(model.State.Phase), online ? Words.Summary(Phase.Online) : Words.Error(model.State.Fault), online, !online));
        received = Text("", 17, Ink, true);
        sent = Text("", 17, Ink, true);
        elapsed = Text("", 17, Ink, true);
        Rates();
        content.Children.Add(Card(Stack(16, Columns("*,Auto", Text(model.Saved!.Device.Name, 16, Ink, true), Pill(online ? "已联网" : "链路已连接")),
            Rule(), Columns("*,*,*", Stack(4, Text("下载", 12, Muted), received), Stack(4, Text("上传", 12, Muted), sent), Stack(4, Text("连接时长", 12, Muted), elapsed)),
            Text(model.State.CanUsePhoneDns ? "手机 DNS 仅在本次共享中生效，需要管理员确认。速率包含局域网通信。" :
                "速率按当前 Wi‑Fi 接口估算，包含局域网通信。", 12, Muted))));
        var recheck = Button("重新验证", "check", model.Recheck);
        var stop = Primary("停止共享", "disconnect", model.Stop);
        if (model.State.CanUsePhoneDns)
            ShowActions(Flat("临时使用手机 DNS", "phone-dns", model.UsePhoneDns), recheck, stop);
        else
            ShowActions(recheck, stop);
    }
    private void Rates()
    {
        if (received == null || sent == null || elapsed == null)
            return;
        received.Text = Words.Rate(model.Rate.Received);
        sent.Text = Words.Rate(model.Rate.Sent);
        elapsed.Text = Words.Duration(model.ConnectedAt);
    }
    private void FailurePage()
    {
        var state = model.State;
        var title = model.Previous switch
        {
            Operation.Pair => "配对未完成",
            Operation.Search => "搜索未完成",
            Operation.Share => "连接已停止",
            _ => "需要处理"
        };
        content.Children.Add(Hero(title, Words.Error(state.Fault), false, true));
        content.Children.Add(Card(Stack(10, Text("最后一步", 12, Muted), Text(Words.Step(model.LastStep), 16, Ink, true),
            Rule(), Text(state.Fault + (state.PeerCode == null ? "" : "  ·  " + state.PeerCode), 13, Muted))));
        if (state.Fault == Fault.Restore || model.Previous == Operation.Load)
            ShowActions(Flat("设置", "manage", () => Navigate(Panel.Preferences)), Primary("重试恢复", "recover", model.Load));
        else if (model.Saved != null)
            ShowActions(Flat("设置", "manage", () => Navigate(Panel.Preferences)), Primary("重新连接", "retry", ConfirmConnection));
        else
            ShowActions(Flat("查看权限", "permissions", () => Navigate(Panel.Preferences)), Primary("重新搜索", "rescan", model.Search));
    }
}
