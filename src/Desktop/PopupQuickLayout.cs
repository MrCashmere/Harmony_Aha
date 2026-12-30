namespace CommShare.Desktop;

internal readonly record struct QuickPanelState(string Device, bool Started, bool Ready, bool Busy,
    bool NeedsPairing, bool WifiAvailable, string Route, SignalFrame Signal, LinkUsage? Usage, string Status)
{
    internal static QuickPanelState Empty => new("", false, false, false, true, false, "auto", default, null, "请先配对手机");
    internal bool Mobile => Ready && Signal.ShowOnTaskbar;
    internal bool Connecting => Started && !Ready && !Busy;
    // After an automatic fallback, requesting "auto" again would keep using
    // mobile data. A deliberate off action must withdraw the phone route.
    internal string? OffRoute => !Ready || !WifiAvailable ? null : Mobile && Route == "auto" ? "wifi" : "auto";
    internal string ToggleName => Connecting ? "取消连接" : !Mobile ? "使用移动数据" : OffRoute switch
    {
        "auto" => "恢复 Wi-Fi 优先", "wifi" => "切回 Wi-Fi", _ => "停止共享"
    };
    internal QuickAction Selected => Route switch
    {
        "phone" => QuickAction.Phone, "wifi" => QuickAction.Wifi, _ => QuickAction.Automatic
    };
    internal string Caption => Busy ? "请稍候" : Connecting ? "正在连接" : Mobile ? Device :
        Ready ? Signal.Network == "wifi" ? "待命" : "已连接" : NeedsPairing ? "配对手机" : "未连接";
}

internal enum QuickAction { Toggle, Details, Back, Automatic, Wifi, Phone, StartStop }
internal enum QuickDock { AboveRight, AboveCenter, AboveLeft, LeftTop, LeftBottom, RightTop, RightBottom }

// Dock around the visible flyout rather than its full-height host window.
// Only a logical edge is saved: a different monitor or DPI can move every pixel.
internal readonly record struct QuickPanelLayout(Rectangle Panel, Rectangle Work, int Dpi)
{
    private static readonly QuickDock[] Docks = Enum.GetValues<QuickDock>();
    internal int D(int size) => (int)Math.Round(size * Dpi / 96d);

    private Rectangle Candidate(QuickDock dock, bool details)
    {
        int width = D(details ? 360 : 120), height = D(details ? 386 : 108);
        int x = Panel.Left + (Panel.Width - width) / 2;
        int gap = D(6);
        if (dock is QuickDock.AboveRight or QuickDock.AboveCenter or QuickDock.AboveLeft)
        {
            int step = details ? 0 : Math.Min(D(108), (Panel.Width - width) / 2);
            if (dock == QuickDock.AboveLeft) x -= step;
            if (dock == QuickDock.AboveRight) x += step;
            return new Rectangle(x, Panel.Top - gap - height, width, height);
        }
        bool left = dock is QuickDock.LeftTop or QuickDock.LeftBottom;
        bool top = dock is QuickDock.LeftTop or QuickDock.RightTop;
        int y = top ? Panel.Top : Panel.Bottom - height;
        if (height <= Work.Height) y = Math.Clamp(y, Work.Top, Work.Bottom - height);
        return new Rectangle(left ? Panel.Left - gap - width : Panel.Right + gap, y, width, height);
    }

    internal (QuickDock Dock, Rectangle Bounds) Place(QuickDock preferred, bool details, Point? drop = null)
    {
        var best = Rectangle.Empty;
        var selected = preferred;
        double nearest = double.MaxValue;
        foreach (var dock in Docks)
        {
            var candidate = Candidate(dock, details);
            if (!Work.Contains(candidate) || Panel.IntersectsWith(candidate)) continue;
            if (!drop.HasValue && dock == preferred) return (dock, candidate);
            double dx = candidate.Left + candidate.Width / 2.0 - (drop?.X ?? Panel.Left);
            double dy = candidate.Top + candidate.Height / 2.0 - (drop?.Y ?? Panel.Top);
            double distance = dx * dx + dy * dy;
            if (distance >= nearest) continue;
            nearest = distance;
            selected = dock;
            best = candidate;
        }
        return (selected, best);
    }
}
