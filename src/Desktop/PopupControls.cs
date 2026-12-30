using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace CommShare.Desktop;

internal static class SignalIcon
{
    internal static Icon Load(bool light, int level, string? radio, Size size)
    {
        string suffix = radio is null ? "" : "-" + radio;
        string name = $"CommShare.Assets.{(light ? "light" : "dark")}-{level}{suffix}.ico";
        using var stream = typeof(SignalIcon).Assembly.GetManifestResourceStream(name) ?? throw new InvalidDataException(name);
        using var source = new Icon(stream, size);
        return (Icon)source.Clone();
    }
}

internal sealed class SurfaceCard : TableLayoutPanel
{
    private PopupTheme theme = PopupTheme.Dark;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal PopupTheme Theme
    {
        get => theme;
        set { theme = value; BackColor = value.Card; Invalidate(); }
    }

    internal SurfaceCard()
    {
        DoubleBuffered = true;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        ColumnCount = 1;
        ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        Margin = Padding.Empty;
        GrowStyle = TableLayoutPanelGrowStyle.AddRows;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (Parent is null || Width <= 2 || Height <= 2) return;
        int d = Math.Min(LogicalToDeviceUnits(32), Math.Min(Width, Height) - 1);
        var bounds = new Rectangle(0, 0, Width - 1, Height - 1);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using (var corners = new GraphicsPath(FillMode.Alternate))
        {
            corners.AddRectangle(Rectangle.Inflate(ClientRectangle, 1, 1));
            corners.AddRoundedRectangle(bounds, new Size(d, d));
            using var exterior = new SolidBrush(Parent.BackColor);
            e.Graphics.FillPath(exterior, corners);
        }
    }
}

// The radio generation is learned separately. Wi-Fi Direct strength alone never implies 4G/5G.
internal sealed class RadioBadge : Control
{
    private readonly Bitmap[] levels = Enumerable.Range(0, 6).Select(level =>
    {
        using var icon = SignalIcon.Load(false, level, null, new Size(64, 64));
        return icon.ToBitmap();
    }).ToArray();
    private int? bars;
    private Traffic activity;

    internal RadioBadge()
    {
        DoubleBuffered = true;
        TabStop = Visible = false;
        Font = new Font("Segoe UI", 9f, FontStyle.Bold);
        Margin = Padding.Empty;
        Size = LogicalToDeviceUnits(new Size(60, 24));
        Anchor = AnchorStyles.Right;
    }

    internal void UpdateSignal(SignalReading reading, Traffic traffic)
    {
        string radio = reading.Radio ?? "";
        bool show = reading.Bars.HasValue || radio.Length != 0 || traffic != Traffic.None;
        if (Text != radio || bars != reading.Bars || activity != traffic)
        {
            Text = radio;
            bars = reading.Bars;
            activity = traffic;
            AccessibleName = $"共享链路信号 {radio} " + (bars.HasValue ? $"{bars} 格" : "") +
                (traffic.HasFlag(Traffic.Upload) ? " 上行" : "") + (traffic.HasFlag(Traffic.Download) ? " 下行" : "");
            Invalidate();
        }
        Visible = show;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        int D(int v) => LogicalToDeviceUnits(v);
        var color = ForeColor;
        int end = Width;
        if (bars is int value)
        {
            end -= D(20);
            PopupControls.DrawTinted(g, levels[value], new Rectangle(end, (Height - D(20)) / 2, D(20), D(20)), color);
        }
        if (activity != Traffic.None)
        {
            end -= D(14);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var fill = new SolidBrush(color);
            int y = Height / 2;
            if (activity.HasFlag(Traffic.Upload))
                g.FillPolygon(fill, new Point[] { new(end, y), new(end + D(3), y - D(5)), new(end + D(6), y) });
            if (activity.HasFlag(Traffic.Download))
                g.FillPolygon(fill, new Point[] { new(end + D(6), y), new(end + D(9), y + D(5)), new(end + D(12), y) });
        }
        TextRenderer.DrawText(g, Text, Font, new Rectangle(0, 0, end, Height), color,
            TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) foreach (var image in levels) image.Dispose();
        base.Dispose(disposing);
    }
}

internal sealed class DeviceAvatar : Control
{
    private readonly bool isPhone;
    private readonly Bitmap glyph;
    private readonly System.Windows.Forms.Timer pulseTimer = new() { Interval = 32 };
    private PopupTheme theme = PopupTheme.Dark;
    private bool connected;
    private bool connecting;
    private float pulsePhase;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal PopupTheme Theme
    {
        get => theme;
        set { if (theme != value) { theme = value; Invalidate(); } }
    }

    internal DeviceAvatar(bool phone, int logicalSize)
    {
        isPhone = phone;
        string name = phone ? "CommShare.Assets.phone.png" : "CommShare.Assets.computer.png";
        using var stream = typeof(DeviceAvatar).Assembly.GetManifestResourceStream(name) ?? throw new InvalidDataException(name);
        using var image = Image.FromStream(stream);
        glyph = new Bitmap(image);
        DoubleBuffered = true;
        TabStop = false;
        Anchor = AnchorStyles.Left;
        Margin = Padding.Empty;
        Size = LogicalToDeviceUnits(new Size(logicalSize, logicalSize));
        pulseTimer.Tick += (_, _) =>
        {
            if (!Visible || !connecting) { pulseTimer.Stop(); return; }
            pulsePhase = (pulsePhase + 0.14f) % (MathF.PI * 2f);
            Invalidate();
        };
    }

    internal void SetConnectionState(bool isConnected, bool isConnecting)
    {
        if (connected == isConnected && connecting == isConnecting) return;
        connected = isConnected;
        connecting = isConnecting;
        SyncPulse();
        Invalidate();
    }

    private void SyncPulse()
    {
        bool shouldRun = isPhone && connecting && Visible && UiMotion.Enabled;
        if (pulseTimer.Enabled != shouldRun) pulseTimer.Enabled = shouldRun;
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        SyncPulse();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var backdrop = theme.Canvas;
        g.Clear(backdrop);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;

        float D(float v) => LogicalToDeviceUnits((int)MathF.Round(v * 10f)) / 10f;

        if (isPhone)
        {
            int pad = LogicalToDeviceUnits(2);
            var box = new Rectangle(0, 0, Width - 1 - pad, Height - 1 - pad);
            using (var bg = new SolidBrush(theme.Tint))
                g.FillEllipse(bg, box);
            DrawGlyph(g, box, theme.Accent);

            // Live status indicator dot at bottom-right
            if (connected || connecting)
            {
                float dot = D(9.0f);
                float dx = Width - dot - D(1.5f);
                float dy = Height - dot - D(1.5f);
                if (connecting)
                {
                    float wave = (MathF.Sin(pulsePhase) + 1f) * 0.5f;
                    float ringGrow = D(2.8f) * wave;
                    int ringAlpha = (int)MathF.Round(130 * (1f - wave));
                    using var ring = new SolidBrush(Color.FromArgb(ringAlpha, theme.Accent));
                    g.FillEllipse(ring, dx - ringGrow, dy - ringGrow, dot + ringGrow * 2f, dot + ringGrow * 2f);
                }
                float cutout = D(2.0f);
                using (var cut = new SolidBrush(backdrop))
                    g.FillEllipse(cut, dx - cutout, dy - cutout, dot + cutout * 2f, dot + cutout * 2f);
                using var fill = new SolidBrush(connected ? theme.Success : theme.Accent);
                g.FillEllipse(fill, dx, dy, dot, dot);
            }
        }
        else
        {
            var box = new Rectangle(0, 0, Width - 1, Height - 1);
            DrawGlyph(g, box, theme.Muted);
        }
    }

    private void DrawGlyph(Graphics g, Rectangle box, Color tint)
    {
        float scale = Math.Min((float)box.Width / glyph.Width, (float)box.Height / glyph.Height) * (isPhone ? 0.64f : 0.90f);
        int width = (int)MathF.Round(glyph.Width * scale);
        int height = (int)MathF.Round(glyph.Height * scale);
        var target = new Rectangle((box.Width - width) / 2, (box.Height - height) / 2, width, height);
        PopupControls.DrawTinted(g, glyph, target, tint);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { pulseTimer.Dispose(); glyph.Dispose(); }
        base.Dispose(disposing);
    }
}

// The check mark follows the confirmed preference, not the current Internet route.
internal sealed class RouteOption : RadioButton
{
    private readonly Font hintFont = new(PopupTheme.Typeface, 9f);
    private bool hovering, pressed;
    internal string Route { get; }

    internal RouteOption(string route, string label, Action<string> choose)
    {
        Route = route;
        Text = label;
        AccessibleName = label;
        if (route == "auto") AccessibleDescription = "优先使用 Wi-Fi";
        AutoCheck = false;
        AutoSize = false;
        DoubleBuffered = true;
        Cursor = Cursors.Hand;
        Height = LogicalToDeviceUnits(route switch { "auto" => 58, "wifi" => 48, _ => 42 });
        Font = new Font(PopupTheme.Typeface, 11f);
        Click += (_, _) => choose(Route);
    }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hovering = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hovering = false; Invalidate(); }
    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); pressed = e.Button == MouseButtons.Left; Invalidate(); }
    protected override void OnMouseCaptureChanged(EventArgs e) { base.OnMouseCaptureChanged(e); pressed = false; Invalidate(); }

    protected override bool ProcessDialogKey(Keys keyData)
    {
        if (keyData == Keys.Enter) { PerformClick(); return true; }
        if (keyData is Keys.Down or Keys.Right or Keys.Up or Keys.Left && Parent is not null)
            return Parent.SelectNextControl(this, keyData is Keys.Down or Keys.Right, true, false, true);
        return base.ProcessDialogKey(keyData);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var theme = ((SurfaceCard)Parent!).Theme;
        var g = e.Graphics;
        g.Clear(theme.Card);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        int D(int v) => LogicalToDeviceUnits(v);
        if (Enabled && (hovering || pressed))
        {
            using var overlay = new SolidBrush(Color.FromArgb(pressed ? 24 : 12, theme.Text));
            g.FillRoundedRectangle(overlay, Rectangle.Inflate(ClientRectangle, 0, -D(3)), new Size(D(20), D(20)));
        }
        if (Focused && ShowFocusCues)
        {
            using var focus = new Pen(theme.Accent, D(1));
            g.DrawRoundedRectangle(focus, Rectangle.Inflate(ClientRectangle, -D(2), -D(2)), new Size(D(16), D(16)));
        }
        int left = D(42);
        Color color = !Enabled ? theme.Muted : Checked ? theme.Accent : theme.Text;
        const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix;
        int middle = Height / 2 + D(Route switch { "auto" => -3, "phone" => 3, _ => 0 });
        var caption = new Rectangle(left, 0, Width - left - D(42), Height);
        if (Route == "auto")
        {
            caption.Height = D(24);
            caption.Y = middle - D(21);
            var sub = new Rectangle(left, middle + D(3), caption.Width, D(18));
            TextRenderer.DrawText(g, AccessibleDescription, hintFont, sub, theme.Muted, flags);
        }
        TextRenderer.DrawText(g, !Enabled && Route == "wifi" ? "Wi-Fi 未连接" : Text, Font, caption, color, flags);
        if (Route != "phone")
        {
            using var line = new Pen(theme.Border);
            g.DrawLine(line, left, Height - 1, Width - D(8), Height - 1);
        }
        g.TranslateTransform(D(18), middle);
        g.ScaleTransform(DeviceDpi / 96f, DeviceDpi / 96f);
        using var pen = new Pen(color, 1.55f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        if (Route == "wifi")
        {
            foreach (int r in new[] { 6, 10, 14 }) g.DrawArc(pen, -r, 7-r, r*2, r*2, 225, 90);
            using var dot = new SolidBrush(color);
            g.FillEllipse(dot, -1.6f, 5, 3.2f, 3.2f);
        }
        else if (Route == "auto")
        {
            g.DrawArc(pen, -10, -5, 10, 10, 145, 125);
            g.DrawArc(pen, 0, -5, 10, 10, -35, 125);
            g.DrawLines(pen, new Point[] { new(-5,-5), new(7,-5), new(4,-8) });
            g.DrawLines(pen, new Point[] { new(5,5), new(-7,5), new(-4,8) });
        }
        else
        {
            g.DrawLines(pen, new Point[] { new(-3,-8), new(-3,8), new(-7,4) });
            g.DrawLines(pen, new Point[] { new(3,8), new(3,-8), new(7,-4) });
        }
        if (!Checked) return;
        g.ResetTransform();
        g.TranslateTransform(Width - D(17), middle);
        g.ScaleTransform(DeviceDpi / 96f, DeviceDpi / 96f);
        g.DrawLines(pen, new Point[] { new(-7,0), new(-2,5), new(7,-5) });
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) hintFont.Dispose();
        base.Dispose(disposing);
    }
}

internal static class PopupControls
{
    internal static void DrawTinted(Graphics g, Bitmap glyph, Rectangle target, Color tint)
    {
        using var attributes = new ImageAttributes();
        attributes.SetColorMatrix(new ColorMatrix
        {
            Matrix00 = 0, Matrix11 = 0, Matrix22 = 0,
            Matrix40 = tint.R / 255f, Matrix41 = tint.G / 255f, Matrix42 = tint.B / 255f
        });
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.DrawImage(glyph, target, 0, 0, glyph.Width, glyph.Height, GraphicsUnit.Pixel, attributes);
    }

    internal static void ApplyWindowFrame(Control window, PopupTheme theme, bool smallCorners = false)
    {
        if (!window.IsHandleCreated) return;
        int corner = smallCorners ? 3 : 2; // DWMWCP_ROUNDSMALL / DWMWCP_ROUND
        if (DwmSetWindowAttribute(window.Handle, 33, ref corner, sizeof(int)) == 0)
        {
            if (window.Region is not null)
            {
                var prev = window.Region;
                window.Region = null;
                prev.Dispose();
            }
            int dark = theme.IsDark ? 1 : 0;
            _ = DwmSetWindowAttribute(window.Handle, 20, ref dark, sizeof(int));
            uint border = (uint)(theme.WindowBorder.R | (theme.WindowBorder.G << 8) | (theme.WindowBorder.B << 16));
            _ = DwmSetWindowAttribute(window.Handle, 34, ref border, sizeof(uint));
            return;
        }
        Round(window, smallCorners ? 8 : 14);
    }

    internal static void Round(Control control, int radius)
    {
        void Update()
        {
            int diameter = Math.Min(control.LogicalToDeviceUnits(radius * 2), Math.Min(control.Width, control.Height));
            if (diameter < 2) return;
            using var path = new GraphicsPath();
            path.AddRoundedRectangle(new Rectangle(0, 0, control.Width, control.Height), new Size(diameter, diameter));
            var previous = control.Region;
            control.Region = new Region(path);
            previous?.Dispose();
        }
        control.SizeChanged += (_, _) => Update();
        control.DpiChangedAfterParent += (_, _) => Update();
        Update();
    }

    internal static void RoundSurface(Control control, int radius, Func<Color>? borderColor = null)
    {
        control.Paint += (_, e) =>
        {
            if (control.Parent is null || control.Width <= 1 || control.Height <= 1) return;
            int diameter = Math.Min(control.LogicalToDeviceUnits(radius * 2), Math.Min(control.Width, control.Height) - 1);
            var rect = new Rectangle(0, 0, control.Width - 1, control.Height - 1);
            using var corners = new GraphicsPath(FillMode.Alternate);
            corners.AddRectangle(Rectangle.Inflate(control.ClientRectangle, 1, 1));
            corners.AddRoundedRectangle(rect, new Size(diameter, diameter));
            using var surface = new SolidBrush(control.Parent.BackColor);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.FillPath(surface, corners);
            if (borderColor is not null)
            {
                using var pen = new Pen(borderColor(), 1f);
                e.Graphics.DrawRoundedRectangle(pen, rect, new Size(diameter, diameter));
            }
        };
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref uint value, int size);
}
