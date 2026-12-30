using System.Runtime.InteropServices;
using System.Text;

namespace CommShare.Desktop;

// All calls into the shell's accessibility tree run on a worker thread. An unknown
// layout has no target. Never guess a position over a native control.
internal sealed class ShellLayout : IDisposable
{
    private readonly List<object> acquired = [];
    private readonly IAutomation automation;
    private readonly IWalker walker;
    private const int BoundsId = 30001, ProcessId = 30002, NameId = 30005, Id = 30011, ClassId = 30012;

    private ShellLayout()
    {
        var type = Type.GetTypeFromCLSID(new Guid("E22AD333-B25F-460C-83D0-0581107395C9"), true)!;
        automation = Keep((IAutomation)Activator.CreateInstance(type)!);
        walker = Keep(automation.RawWalker());
    }

    private T Keep<T>(T instance) where T : class?
    {
        if (instance is not null) acquired.Add(instance);
        return instance;
    }

    public void Dispose()
    {
        for (int i = acquired.Count - 1; i >= 0; i--) Marshal.ReleaseComObject(acquired[i]);
        acquired.Clear();
    }

    internal static Rectangle FindNetwork()
    {
        using var ui = new ShellLayout();
        return ui.NetworkGlyph();
    }

    internal static Rectangle FindAppIcon(string tooltip, Point? click)
    {
        using var ui = new ShellLayout();
        if (click is { } point)
        {
            // The overflow flyout is a separate window. Its icon can disappear
            // before this query completes, in which case keep the click point.
            var node = ui.Keep(ui.automation.FromPoint(point));
            for (int i = 0; i < 5 && node != null; i++, node = ui.Keep(ui.walker.Parent(node)))
            {
                if (node.Property(NameId) as string != tooltip) continue;
                var bounds = Bounds(node);
                if (bounds.Contains(point)) return bounds;
            }
            return Rectangle.Empty;
        }
        var tray = FindWindow("Shell_TrayWnd", null);
        if (tray == 0 || !GetWindowRect(tray, out var box)) return Rectangle.Empty;
        var bar = Rectangle.FromLTRB(box.Left, box.Top, box.Right, box.Bottom);
        var row = ui.FindRepeater(ui.Keep(ui.automation.FromHandle(tray)), 0);
        var overflow = Rectangle.Empty;
        if (row != null)
        {
            foreach (var button in ui.Children(row))
            {
                var bounds = Bounds(button);
                if (bounds.IsEmpty || !bar.Contains(bounds)) continue;
                if (button.Property(NameId) as string == tooltip) return bounds;
                if (button.Property(ClassId) is string kind && kind.Contains("Chevron", StringComparison.Ordinal))
                    overflow = bounds;
            }
        }
        return !overflow.IsEmpty ? overflow : ui.NetworkGlyph();
    }

    internal static nint ActivePanel()
    {
        var hwnd = GetForegroundWindow();
        var name = new StringBuilder(64);
        return hwnd != 0 && GetClassName(hwnd, name, name.Capacity) > 0 &&
            name.ToString() == "ControlCenterWindow" ? hwnd : 0;
    }

    internal static bool IsQuickSettingsHost(nint panel)
    {
        if (panel == 0 || GetWindowThreadProcessId(panel, out int pid) == 0) return false;
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            var path = process.MainModule?.FileName;
            if (string.Equals(path, Path.Combine(Environment.SystemDirectory, "ShellHost.exe"),
                StringComparison.OrdinalIgnoreCase)) return true;
            var systemApps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SystemApps");
            return path != null && path.StartsWith(systemApps + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                Path.GetFileNameWithoutExtension(path) is "ShellExperienceHost" or "ShellHost";
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { return false; }
    }

    internal static QuickPanelLayout? MeasureQuickSettings(nint panel)
    {
        if (panel == 0 || panel != ActivePanel() || !GetWindowRect(panel, out var host)) return null;
        var work = Screen.FromHandle(panel).WorkingArea;
        var bounds = Rectangle.Intersect(work, Rectangle.FromLTRB(host.Left, host.Top, host.Right, host.Bottom));
        int dpi = (int)GetDpiForWindow(panel);
        if (dpi <= 0 || bounds.Width < 220 * dpi / 96 || bounds.Width > 600 * dpi / 96 ||
            bounds.Height < 150 * dpi / 96) return null;
        // On Windows 11 the transparent part of ControlCenterWindow spans the
        // monitor. Hit-test its actual bounds without reading any tile labels.
        int middle = bounds.Left + bounds.Width / 2;
        int inside = bounds.Bottom - 52 * dpi / 96;
        bool Contains(int x, int y) => Hit(new Rectangle(x, y, 1, 1), panel);
        if (!Contains(middle, inside)) return null;
        int Edge(int outside, int within, bool vertical)
        {
            while (Math.Abs(within - outside) > 1)
            {
                int next = outside + (within - outside) / 2;
                if (vertical ? Contains(middle, next) : Contains(next, inside)) within = next;
                else outside = next;
            }
            return within;
        }
        var visible = Rectangle.FromLTRB(Edge(bounds.Left - 1, middle, false), Edge(bounds.Top - 1, inside, true),
            Edge(bounds.Right, middle, false) + 1, Edge(bounds.Bottom, inside, true) + 1);
        if (visible.Width < 220 * dpi / 96 || visible.Height < 150 * dpi / 96 || ActivePanel() != panel)
            return null;
        return new(visible, work, dpi);
    }

    private IEnumerable<INode> Children(INode root, bool reverse = false)
    {
        var child = Keep(reverse ? walker.Last(root) : walker.First(root));
        for (int i = 0; child is not null && i < 20; ++i)
        {
            yield return child;
            child = Keep(reverse ? walker.Previous(child) : walker.Next(child));
        }
    }

    private static Rectangle Bounds(INode node)
    {
        if (node.Property(BoundsId) is not double[] { Length: 4 } b || b[2] <= 0 || b[3] <= 0) return Rectangle.Empty;
        return new((int)Math.Round(b[0]), (int)Math.Round(b[1]), (int)Math.Round(b[2]), (int)Math.Round(b[3]));
    }

    internal static bool Hit(Rectangle bounds, nint hwnd)
    {
        if (hwnd == 0) return false;
        Point p = new(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
        nint top = GetAncestor(WindowFromPoint(p), 2);
        if (top == hwnd) return true;
        // WindowFromPoint does not skip WS_DISABLED top-level popup overlays (e.g. Shell_SystemDim);
        // ChildWindowFromPointEx on the desktop with CWP_SKIPINVISIBLE|CWP_SKIPDISABLED|CWP_SKIPTRANSPARENT (7) does.
        return top != 0 && !IsWindowEnabled(top) &&
            ChildWindowFromPointEx(GetDesktopWindow(), p, 0x0007) == hwnd;
    }

    private INode? FindRepeater(INode? node, int depth)
    {
        if (node is null || depth > 5) return null;
        if (node.Property(Id) as string == "TaskbarFrameRepeater") return node;
        foreach (var child in Children(node))
        {
            var found = FindRepeater(child, depth + 1);
            if (found is not null) return found;
        }
        return null;
    }

    private Rectangle NetworkGlyph()
    {
        var tray = FindWindow("Shell_TrayWnd", null);
        if (tray == 0 || !GetWindowRect(tray, out var box)) return Rectangle.Empty;
        int size = (int)Math.Round(GetDpiForWindow(tray) / 6.0);
        var bar = Rectangle.FromLTRB(box.Left, box.Top, box.Right, box.Bottom);
        if (size < 12 || bar.Width < 10 * size || bar.Height < size) return Rectangle.Empty;
        GetWindowThreadProcessId(tray, out int pid);
        // Enter through the clock side when exposed, and fall back to walking down from
        // Shell_TrayWnd when FromPoint returns the top-level window (e.g. under XAML Islands or Shell_SystemDim).
        Point entry = new(bar.Right - 2 * size, bar.Top + bar.Height / 2);
        INode? row = null;
        if (Hit(new Rectangle(entry.X - 1, entry.Y - 1, 2, 2), tray))
        {
            row = Keep(automation.FromPoint(entry));
            for (int i = 0; i < 5 && row is not null && row.Property(Id) as string != "TaskbarFrameRepeater"; ++i)
                row = Keep(walker.Parent(row));
        }
        if (row?.Property(Id) as string != "TaskbarFrameRepeater")
            row = FindRepeater(Keep(automation.FromHandle(tray)), 0);
        if (row is null || row.Property(Id) as string != "TaskbarFrameRepeater" ||
            row.Property(ProcessId) is not int owner || owner != pid) return Rectangle.Empty;
        foreach (var button in Children(row, reverse: true))
        {
            if (button.Property(Id) as string != "SystemTrayIcon" ||
                button.Property(ClassId) as string is not ("SystemTray.AccentButton" or "SystemTray.OmniButton"
                    or "SystemTray.OmniButtonRight" or "SystemTray.OmniButtonLeft" or "SystemTray.OmniButtonCenter"
                    or "SystemTray.NormalButton" or "SystemTray.NetworkButton")) continue;
            string? buttonName = button.Property(NameId) as string;
            bool isNetworkButton = IsNetworkButtonName(buttonName);
            var buttonBounds = Bounds(button);
            foreach (var glyph in Children(button))
            {
                if (glyph.Property(Id) as string != "InnerTextBlock" || glyph.Property(NameId) is not string { Length: 1 } name)
                    continue;
                char ch = name[0];
                if (!IsNetworkGlyph(ch) && !(isNetworkButton && ch is >= '\uE000' and <= '\uF8FF' && !IsAudioOrPowerGlyph(ch)))
                    continue;
                var raw = Bounds(glyph);
                if (Math.Abs(raw.Width - size) > 6 || Math.Abs(raw.Height - size) > 6) continue;
                var normalized = new Rectangle(
                    raw.Left + (raw.Width - size) / 2,
                    raw.Top + (raw.Height - size) / 2,
                    size, size);
                if (bar.Contains(normalized) && (buttonBounds.IsEmpty || buttonBounds.Contains(normalized)) && Hit(normalized, tray))
                    return normalized;
            }
        }
        return Rectangle.Empty;
    }

    internal static bool IsNetworkButtonName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        string trimmed = name.TrimStart();
        return trimmed.StartsWith("Network", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("网络", StringComparison.Ordinal) ||
            trimmed.StartsWith("No internet", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("无 Internet", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("未连接", StringComparison.Ordinal) ||
            trimmed.StartsWith("Internet access", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("Airplane mode", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("飞行模式", StringComparison.Ordinal);
    }

    private static bool IsAudioOrPowerGlyph(char glyph) => glyph is '\uE74F' or '\uE767' or '\uE992' or '\uE993' or '\uE994' or '\uE995' or '\uEA85' or
        >= '\uE850' and <= '\uE862' or >= '\uEBAA' and <= '\uEBC0' or >= '\uF8C0' and <= '\uF8F0';

    internal static bool IsNetworkGlyph(char glyph) => glyph is >= '\uEC37' and <= '\uEC3F' or
        >= '\uEB5E' and <= '\uEB63' or >= '\uF473' and <= '\uF476' or
        '\uE701' or '\uE709' or '\uE839' or '\uEE77' or '\uF384' or '\uF385' or '\uF386' or '\uE774' or '\uF49A';

    // Minimal UIAutomationClient.h vtables. Unused methods retain their native order.
    [ComImport, Guid("30CBE57D-D9D0-452A-AB13-7AC5AC4825EE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAutomation
    {
        void CompareElements(); void CompareRuntimeIds(); void GetRootElement();
        INode? FromHandle(nint hwnd);
        INode? FromPoint(Point point);
        void Focused(); void RootCache(); void HandleCache(); void PointCache(); void FocusedCache();
        void CreateTreeWalker(); void ControlWalker(); void ContentWalker();
        IWalker RawWalker();
    }

    [ComImport, Guid("D22108AA-8AC5-49A5-837B-37BBB3D7591E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface INode
    {
        void SetFocus(); void RuntimeId(); void FindFirst(); void FindAll(); void FirstCache(); void AllCache(); void Cache();
        [return: MarshalAs(UnmanagedType.Struct)] object? Property(int id);
    }

    [ComImport, Guid("4042C624-389C-4AFC-A630-9DF854A541FC"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWalker
    {
        INode? Parent(INode element);
        INode? First(INode element);
        INode? Last(INode element);
        INode? Next(INode element);
        INode? Previous(INode element);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out int pid);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(Point p);
    [DllImport("user32.dll")] private static extern nint GetDesktopWindow();
    [DllImport("user32.dll")] private static extern nint ChildWindowFromPointEx(nint hwndParent, Point pt, uint flags);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint hwnd, uint flags);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out Rect result);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint hwnd, StringBuilder name, int count);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern nint FindWindow(string cls, string? title);
}
