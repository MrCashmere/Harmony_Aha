using System.ComponentModel;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace CommShare.Desktop;

// The shell keeps its native button and handles all pointer input. This
// click-through layered child of Shell_TrayWnd is pre-attached while the taskbar
// is in Band 1 so DWM automatically promotes it into Band 6 whenever
// ControlCenterWindow opens, and keeps it hidden unless the verified phone route
// is active.
internal sealed class ShellIndicator : IDisposable
{
    private readonly System.Windows.Forms.Timer refresh = new() { Interval = 250 };
    private nint handle;
    private nint parentTray;
    private bool locating;
    private bool disposed;
    private bool popupFallback;
    private int transientEmptyCount;
    private Color backColor;
    private SignalFrame frame;
    private Icon? icon;
    private (int Level, string? Radio, bool Light, int Size) cached;

    internal bool Visible { get; private set; }
    internal Rectangle Bounds { get; private set; }

    internal ShellIndicator()
    {
        refresh.Tick += (_, _) => Locate();
        TryPreAttach();
    }

    internal void UpdateSignal(SignalFrame next)
    {
        frame = next;
        refresh.Enabled = frame.ShowOnTaskbar;
        if (refresh.Enabled) Locate();
        else
        {
            transientEmptyCount = 0;
            HideWindow();
            if (handle == 0 || popupFallback) TryPreAttach();
        }
    }

    private void TryPreAttach()
    {
        if (disposed) return;
        nint tray = ShellLayout.FindWindow("Shell_TrayWnd", null);
        if (tray != 0) TryEnsureChild(tray, Point.Empty, new Size(16, 16));
    }

    private bool TryEnsureChild(nint tray, Point clientPt, Size size)
    {
        if (handle != 0 && !popupFallback && parentTray == tray && IsWindow(handle)) return true;
        if (tray == 0) return false;
        if (GetWindowBand(tray, out uint band) && band != 1) return false;
        HideAndDestroy();
        // WS_CHILD | WS_CLIPSIBLINGS (0x44000000, initially hidden),
        // WS_EX_NOACTIVATE | WS_EX_LAYERED | WS_EX_TRANSPARENT (0x08080020).
        handle = CreateWindowExW(0x08080020, "Static", "", 0x44000000,
            clientPt.X, clientPt.Y, Math.Max(1, size.Width), Math.Max(1, size.Height),
            tray, 0, 0, 0);
        if (handle == 0)
        {
            parentTray = 0;
            return false;
        }
        parentTray = tray;
        popupFallback = false;
        return true;
    }

    private async void Locate()
    {
        if (locating || !frame.ShowOnTaskbar || disposed) return;
        locating = true;
        try
        {
            var area = await Task.Run(ShellLayout.FindNetwork);
            if (disposed || !frame.ShowOnTaskbar) return;
            nint tray = ShellLayout.FindWindow("Shell_TrayWnd", null);
            if (tray == 0)
            {
                transientEmptyCount = 0;
                HideAndDestroy();
                return;
            }
            if (!area.IsEmpty)
            {
                transientEmptyCount = 0;
                if (!ShellLayout.Hit(area, tray)) { HideWindow(); return; }
                Present(area, tray);
                return;
            }
            // Ride through brief single-frame XAML hover/state animations without blinking,
            // while hiding immediately if another window covers the taskbar.
            if (Visible && !Bounds.IsEmpty && transientEmptyCount < 3 && ShellLayout.Hit(Bounds, tray))
            {
                transientEmptyCount++;
                Present(Bounds, tray);
                return;
            }
            transientEmptyCount = 0;
            HideWindow();
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or Win32Exception or ArgumentException
            or UnauthorizedAccessException or InvalidCastException or InvalidComObjectException or NotSupportedException)
        {
            transientEmptyCount = 0;
            if (!disposed) HideWindow();
        }
        finally { locating = false; }
    }

    private void Present(Rectangle area, nint tray)
    {
        // Sample only the native taskbar's padding, outside the network glyph.
        var dc = GetDC(0);
        if (dc == 0) { HideWindow(); return; }
        uint background;
        try
        {
            background = GetPixel(dc, area.Left + area.Width / 2, area.Top - 2);
            if (background == uint.MaxValue)
                background = GetPixel(dc, area.Left + area.Width / 2, area.Bottom + 1);
        }
        finally { ReleaseDC(0, dc); }
        if (background == uint.MaxValue) { HideWindow(); return; }
        var sampled = ColorTranslator.FromWin32((int)background);
        bool light = sampled.GetBrightness() > .5f;
        bool needRepaint = Bounds != area || !Visible;
        if (backColor != sampled)
        {
            backColor = sampled;
            needRepaint = true;
        }
        var key = (frame.Bars ?? 0, frame.Radio, light, area.Width);
        if (icon is null || cached != key)
        {
            var next = SignalIcon.Load(light, key.Item1, frame.Radio, area.Size);
            icon?.Dispose();
            icon = next;
            cached = key;
            needRepaint = true;
        }

        Point clientPt = new(area.X, area.Y);
        if (!ScreenToClient(tray, ref clientPt)) { HideWindow(); return; }

        if (handle == 0 || popupFallback || parentTray != tray || !IsWindow(handle))
        {
            if (TryEnsureChild(tray, clientPt, area.Size))
                needRepaint = true;
            else if (handle == 0 || !IsWindow(handle))
            {
                HideAndDestroy();
                // WS_POPUP fallback when CommShare started while taskbar was already in Band 6;
                // upgrades to WS_CHILD automatically on the first tick after Band returns to 1.
                handle = CreateWindowExW(0x080800A8, "Static", "", unchecked((int)0x80000000),
                    area.X, area.Y, area.Width, area.Height, 0, 0, 0, 0);
                if (handle == 0) { Visible = false; return; }
                parentTray = 0;
                popupFallback = true;
                needRepaint = true;
            }
        }

        Point dst = popupFallback ? area.Location : clientPt;
        if (needRepaint)
        {
            using var surface = new Bitmap(area.Width, area.Height, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(surface))
            {
                g.Clear(Color.FromArgb(255, sampled.R, sampled.G, sampled.B));
                if (icon is not null) g.DrawIcon(icon, new Rectangle(0, 0, area.Width, area.Height));
            }
            PushLayeredBitmap(handle, surface, dst);
        }

        Bounds = area;
        Visible = true;
        SetWindowPos(handle, popupFallback ? -1 : 0, dst.X, dst.Y, area.Width, area.Height, 0x0050); // SWP_SHOWWINDOW | SWP_NOACTIVATE
    }

    private static void PushLayeredBitmap(nint hwnd, Bitmap surface, Point dst)
    {
        nint screenDc = GetDC(0);
        if (screenDc == 0) return;
        nint memDc = CreateCompatibleDC(screenDc);
        if (memDc == 0) { ReleaseDC(0, screenDc); return; }
        nint hBmp = surface.GetHbitmap(Color.FromArgb(0));
        nint old = SelectObject(memDc, hBmp);
        try
        {
            var ptDst = new NativePoint { X = dst.X, Y = dst.Y };
            var sz = new NativeSize { Cx = surface.Width, Cy = surface.Height };
            var ptSrc = new NativePoint { X = 0, Y = 0 };
            var blend = new BlendFunction { Op = 0, Flags = 0, Alpha = 255, Format = 1 }; // AC_SRC_ALPHA
            UpdateLayeredWindow(hwnd, screenDc, ref ptDst, ref sz, memDc, ref ptSrc, 0, ref blend, 2); // ULW_ALPHA
        }
        finally
        {
            SelectObject(memDc, old);
            DeleteObject(hBmp);
            DeleteDC(memDc);
            ReleaseDC(0, screenDc);
        }
    }

    private void HideWindow()
    {
        Visible = false;
        if (handle != 0 && IsWindow(handle)) ShowWindow(handle, 0);
    }

    private void HideAndDestroy()
    {
        Visible = false;
        parentTray = 0;
        popupFallback = false;
        if (handle != 0)
        {
            if (IsWindow(handle)) DestroyWindow(handle);
            handle = 0;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        refresh.Dispose();
        HideAndDestroy();
        icon?.Dispose();
        icon = null;
    }

    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct NativeSize { public int Cx, Cy; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)] private struct BlendFunction { public byte Op, Flags, Alpha, Format; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowExW(int exStyle, string cls, string title, int style,
        int x, int y, int w, int h, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool GetWindowBand(nint hwnd, out uint pdwBand);
    [DllImport("user32.dll")] private static extern bool UpdateLayeredWindow(nint hwnd, nint hdcDst, ref NativePoint pptDst,
        ref NativeSize psize, nint hdcSrc, ref NativePoint pptSrc, uint crKey, ref BlendFunction pblend, uint dwFlags);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, int flags);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int cmdShow);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool ScreenToClient(nint hwnd, ref Point pt);
    [DllImport("user32.dll")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hwnd, nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint hdc, nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] private static extern uint GetPixel(nint dc, int x, int y);
}
