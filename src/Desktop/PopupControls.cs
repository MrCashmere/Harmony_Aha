using System.ComponentModel;
using System.Drawing.Drawing2D;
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
    private int cornerRadius = 14;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal PopupTheme Theme
    {
        get => theme;
        set { theme = value; BackColor = value.Card; Invalidate(); }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal int CornerRadius
    {
        get => cornerRadius;
        set { cornerRadius = value; Invalidate(); }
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
        int d = Math.Min(LogicalToDeviceUnits(cornerRadius * 2), Math.Min(Width, Height) - 1);
        var bounds = new Rectangle(0, 0, Width - 1, Height - 1);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using (var corners = new GraphicsPath(FillMode.Alternate))
        {
            corners.AddRectangle(Rectangle.Inflate(ClientRectangle, 1, 1));
            corners.AddRoundedRectangle(bounds, new Size(d, d));
            using var exterior = new SolidBrush(Parent.BackColor);
            e.Graphics.FillPath(exterior, corners);
        }
        using var border = new Pen(theme.Border, 1f);
        e.Graphics.DrawRoundedRectangle(border, bounds, new Size(d, d));
    }
}

internal sealed class RadioBadge : Control
{
    private PopupTheme theme = PopupTheme.Dark;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal PopupTheme Theme
    {
        get => theme;
        set { if (theme != value) { theme = value; Invalidate(); } }
    }

    internal RadioBadge()
    {
        DoubleBuffered = true;
        TabStop = false;
        Visible = false;
        Font = new Font("Segoe UI", 7.5f, FontStyle.Bold);
        Margin = Padding.Empty;
    }

    internal void SetRadio(string? radio)
    {
        string next = radio?.Trim() ?? "";
        bool show = next.Length > 0;
        if (Text == next && Visible == show) return;
        Text = next;
        if (show) UpdateSize();
        Visible = show;
        Invalidate();
    }

    private void UpdateSize()
    {
        var text = TextRenderer.MeasureText(Text, Font, Size.Empty, TextFormatFlags.NoPadding);
        Size = new Size(text.Width + LogicalToDeviceUnits(10), text.Height + LogicalToDeviceUnits(3));
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        if (Text.Length > 0) UpdateSize();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(theme.Card);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var rect = new Rectangle(0, 0, Math.Max(2, Width - 1), Math.Max(2, Height - 1));
        int d = Math.Min(LogicalToDeviceUnits(10), Math.Min(rect.Width, rect.Height));
        using (var fill = new SolidBrush(theme.Tint))
            g.FillRoundedRectangle(fill, rect, new Size(d, d));
        using (var pen = new Pen(theme.AccentBorder, 1f))
            g.DrawRoundedRectangle(pen, rect, new Size(d, d));
        TextRenderer.DrawText(g, Text, Font, ClientRectangle, theme.Accent,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
    }
}

internal sealed class DeviceAvatar : Control
{
    private readonly bool isPhone;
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
        var backdrop = isPhone ? theme.Card : theme.Canvas;
        g.Clear(backdrop);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;

        float D(float v) => LogicalToDeviceUnits((int)MathF.Round(v * 10f)) / 10f;

        if (isPhone)
        {
            int pad = LogicalToDeviceUnits(2);
            var box = new Rectangle(0, 0, Width - 1 - pad, Height - 1 - pad);
            int radius = Math.Min(LogicalToDeviceUnits(24), Math.Min(box.Width, box.Height));
            using (var bg = new SolidBrush(theme.Tint))
                g.FillRoundedRectangle(bg, box, new Size(radius, radius));
            using (var border = new Pen(theme.AccentBorder, 1f))
                g.DrawRoundedRectangle(border, box, new Size(radius, radius));

            // Crisp vector smartphone silhouette centered inside the squircle
            float pw = box.Width * 0.36f;
            float ph = box.Height * 0.56f;
            float px = box.X + (box.Width - pw) / 2f;
            float py = box.Y + (box.Height - ph) / 2f;
            float stroke = Math.Max(1.4f, D(1.6f));
            using var pen = new Pen(theme.Accent, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            using var bodyPath = RoundedRectPath(px, py, pw, ph, D(3.2f));
            g.DrawPath(pen, bodyPath);
            // Speaker notch / bottom bar
            float barW = pw * 0.34f;
            g.DrawLine(pen, px + (pw - barW) / 2f, py + ph - D(3.0f), px + (pw + barW) / 2f, py + ph - D(3.0f));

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
            int radius = Math.Min(LogicalToDeviceUnits(14), Math.Min(box.Width, box.Height));
            using (var bg = new SolidBrush(theme.Secondary))
                g.FillRoundedRectangle(bg, box, new Size(radius, radius));
            using (var border = new Pen(theme.Border, 1f))
                g.DrawRoundedRectangle(border, box, new Size(radius, radius));

            // Crisp vector laptop glyph
            float sw = Width * 0.50f;
            float sh = Height * 0.36f;
            float sx = (Width - sw) / 2f;
            float sy = Height * 0.25f;
            float stroke = Math.Max(1.3f, D(1.4f));
            using var pen = new Pen(theme.Muted, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            using var screenPath = RoundedRectPath(sx, sy, sw, sh, D(1.8f));
            g.DrawPath(pen, screenPath);
            float baseY = sy + sh + D(2.4f);
            float baseInset = D(2.2f);
            g.DrawLine(pen, sx - baseInset, baseY, sx + sw + baseInset, baseY);
        }
    }

    private static GraphicsPath RoundedRectPath(float x, float y, float w, float h, float r)
    {
        float d = Math.Min(r * 2f, Math.Min(w, h));
        var path = new GraphicsPath();
        path.AddArc(x, y, d, d, 180, 90);
        path.AddArc(x + w - d, y, d, d, 270, 90);
        path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        path.AddArc(x, y + h - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) pulseTimer.Dispose();
        base.Dispose(disposing);
    }
}

internal sealed class RouteStrip : Control
{
    private readonly System.Windows.Forms.Timer animTimer = new() { Interval = 16 };
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal PopupTheme Theme { get; set; } = PopupTheme.Dark;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool Interactive { get; set; }
    internal event Action<string>? RouteSelected;

    private SignalFrame current;
    private int hoveredSlot = -1;
    private int pressedSlot = -1;
    private bool pillInitialized;
    private float pillPos = 1f;
    private float pillFrom = 1f;
    private float pillTarget = 1f;
    private float pillProgress = 1f;
    private float hoverWifi, hoverPhone, pressAnim;
    private float wavePhase;

    internal RouteStrip()
    {
        DoubleBuffered = true;
        TabStop = false;
        AccessibleRole = AccessibleRole.StaticText;
        Font = new Font("Microsoft YaHei UI", 8.75f, FontStyle.Bold);
        animTimer.Tick += (_, _) => StepAnimation();
    }

    internal void ShowNetwork(SignalFrame frame)
    {
        bool wasConnecting = current.Connecting;
        string? previousNet = current.Network;
        if (current == frame) return;
        current = frame;

        float nextTarget = frame.Network == "wifi" ? 0f : 1f;
        if (!pillInitialized || !Visible || !UiMotion.Enabled)
        {
            pillInitialized = true;
            pillPos = pillFrom = pillTarget = nextTarget;
            pillProgress = 1f;
        }
        else if (MathF.Abs(nextTarget - pillTarget) > 0.01f)
        {
            pillFrom = pillPos;
            pillTarget = nextTarget;
            pillProgress = 0f;
            if (!animTimer.Enabled) animTimer.Start();
        }

        if (frame.Connecting && Visible && UiMotion.Enabled && !animTimer.Enabled)
            animTimer.Start();

        if (previousNet != frame.Network || wasConnecting != frame.Connecting)
        {
            AccessibleName = frame.Connecting ? "正在连接手机" : frame.Network switch
            {
                "wifi" => "当前使用 Wi-Fi", "phone" => "当前使用移动数据", _ => "由系统选择网络"
            };
        }
        Invalidate();
    }

    private void KickAnimation()
    {
        if (!UiMotion.Enabled)
        {
            hoverWifi = hoveredSlot == 0 ? 1f : 0f;
            hoverPhone = hoveredSlot == 1 ? 1f : 0f;
            pressAnim = pressedSlot >= 0 ? 1f : 0f;
            pillPos = pillTarget;
            pillProgress = 1f;
            animTimer.Stop();
            Invalidate();
            return;
        }
        if (Visible && !animTimer.Enabled) animTimer.Start();
    }

    private void StepAnimation()
    {
        if (!Visible) { animTimer.Stop(); return; }
        bool moving = false;
        if (pillProgress < 1f)
        {
            pillProgress = Math.Min(1f, pillProgress + 0.09f); // ~180 ms at 60 fps
            pillPos = pillFrom + (pillTarget - pillFrom) * UiMotion.EaseOutCubic(pillProgress);
            moving = true;
        }
        moving |= UiMotion.StepTowards(ref hoverWifi, hoveredSlot == 0 ? 1f : 0f, 0.16f);
        moving |= UiMotion.StepTowards(ref hoverPhone, hoveredSlot == 1 ? 1f : 0f, 0.16f);
        moving |= UiMotion.StepTowards(ref pressAnim, pressedSlot >= 0 ? 1f : 0f, 0.28f);
        if (current.Connecting)
        {
            wavePhase = (wavePhase + 0.15f) % (MathF.PI * 2f);
            moving = true;
        }
        Invalidate();
        if (!moving) animTimer.Stop();
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (!Visible)
        {
            animTimer.Stop();
            hoveredSlot = pressedSlot = -1;
            hoverWifi = hoverPhone = pressAnim = 0f;
            pillPos = pillTarget;
            pillProgress = 1f;
        }
        else if (current.Connecting && UiMotion.Enabled && !animTimer.Enabled)
        {
            animTimer.Start();
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int next = HitSlot(e.X);
        if (next != hoveredSlot)
        {
            hoveredSlot = next;
            Cursor = next >= 0 ? Cursors.Hand : Cursors.Default;
            KickAnimation();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (hoveredSlot != -1 || pressedSlot != -1)
        {
            hoveredSlot = pressedSlot = -1;
            Cursor = Cursors.Default;
            KickAnimation();
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        int hit = HitSlot(e.X);
        if (hit >= 0) { pressedSlot = hit; KickAnimation(); }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (pressedSlot != -1) { pressedSlot = -1; KickAnimation(); }
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button != MouseButtons.Left) return;
        int hit = HitSlot(e.X);
        if (hit == 0) RouteSelected?.Invoke("wifi");
        else if (hit == 1) RouteSelected?.Invoke("phone");
    }

    private int HitSlot(int x)
    {
        if (!Interactive || current.Connecting) return -1;
        int half = Width / 2;
        if (half <= LogicalToDeviceUnits(24)) return -1;
        if (x >= 0 && x < half) return 0;
        if (x >= half && x < Width) return 1;
        return -1;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Theme.Card);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;

        int D(int value) => LogicalToDeviceUnits(value);
        if (Width < D(80) || Height < D(20)) return;

        // 1. Recessed segmented track
        var trackRect = new Rectangle(0, 0, Width - 1, Height - 1);
        int trackDia = Math.Min(D(20), trackRect.Height);
        using (var trackBrush = new SolidBrush(Theme.Track))
            g.FillRoundedRectangle(trackBrush, trackRect, new Size(trackDia, trackDia));
        using (var trackPen = new Pen(Theme.Border, 1f))
            g.DrawRoundedRectangle(trackPen, trackRect, new Size(trackDia, trackDia));

        int pad = D(3);
        float slotWidth = (Width - 1 - pad * 2) / 2f;
        float slotHeight = Height - 1 - pad * 2;
        int pillDia = Math.Max(4, Math.Min(D(15), (int)slotHeight));

        // 2. Subtle hover highlight on inactive slot
        DrawHoverSlot(0, hoverWifi);
        DrawHoverSlot(1, hoverPhone);

        void DrawHoverSlot(int index, float alpha)
        {
            float activeWeight = index == 0 ? 1f - pillPos : pillPos;
            float visibleHover = alpha * (1f - activeWeight * 0.85f);
            if (visibleHover <= 0.02f) return;
            var r = new Rectangle(
                (int)MathF.Round(pad + index * slotWidth),
                pad,
                (int)MathF.Round(slotWidth),
                (int)MathF.Round(slotHeight));
            using var hoverBrush = new SolidBrush(Color.FromArgb((int)(18 * visibleHover), Theme.Text));
            g.FillRoundedRectangle(hoverBrush, r, new Size(pillDia, pillDia));
        }

        // 3. Sliding active indicator pill (only shown when wifi/phone/connecting is active)
        bool showPill = current.Connecting || current.Network is "wifi" or "phone";
        if (showPill)
        {
            float pressInset = pressedSlot >= 0 ? D(1) * UiMotion.EaseOutCubic(pressAnim) : 0f;
            float pillX = pad + pillPos * slotWidth + pressInset;
            var pillRect = new Rectangle(
                (int)MathF.Round(pillX),
                (int)MathF.Round(pad + pressInset),
                Math.Max(4, (int)MathF.Round(slotWidth - pressInset * 2f)),
                Math.Max(4, (int)MathF.Round(slotHeight - pressInset * 2f)));
            using (var pillFill = new SolidBrush(Theme.TrackActive))
                g.FillRoundedRectangle(pillFill, pillRect, new Size(pillDia, pillDia));
            using (var pillBorder = new Pen(Theme.AccentBorder, 1f))
                g.DrawRoundedRectangle(pillBorder, pillRect, new Size(pillDia, pillDia));
        }

        // 4. Segment icons & labels with smoothly interpolated active weights
        float wifiWeight = showPill ? 1f - pillPos : 0f;
        float phoneWeight = showPill ? pillPos : 0f;
        DrawSegment(0, "Wi-Fi", wifi: true, weight: wifiWeight, hover: hoverWifi);
        DrawSegment(1, "移动数据", wifi: false, weight: phoneWeight, hover: hoverPhone);

        void DrawSegment(int index, string label, bool wifi, float weight, float hover)
        {
            int left = (int)MathF.Round(pad + index * slotWidth);
            int width = (int)MathF.Round(slotWidth);
            var inactiveColor = UiMotion.Lerp(Theme.Muted, Theme.Text, hover * 0.65f);
            var color = UiMotion.Lerp(inactiveColor, Theme.Accent, weight);

            var textSize = TextRenderer.MeasureText(g, label, Font, Size.Empty, TextFormatFlags.NoPadding);
            int iconBox = D(18);
            int gap = D(6);
            int startX = left + (width - textSize.Width - iconBox - gap) / 2;
            int centerY = Height / 2;

            if (wifi)
            {
                float stroke = Math.Max(1.5f, D(16) / 10f);
                using var pen = new Pen(color, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                using var dotBrush = new SolidBrush(color);
                float cx = startX + iconBox / 2f;
                float cy = centerY + D(5);
                foreach (float rad in new[] { D(45) / 10f, D(78) / 10f, D(110) / 10f })
                    g.DrawArc(pen, cx - rad, cy - rad, rad * 2f, rad * 2f, 226, 88);
                float dot = D(28) / 10f;
                g.FillEllipse(dotBrush, cx - dot / 2f, cy - dot * 0.7f, dot, dot);
            }
            else
            {
                // Crisp vector 5-bar cellular signal meter (animated wave while connecting!)
                float barW = Math.Max(1.8f, D(22) / 10f);
                float barGap = Math.Max(1.2f, D(15) / 10f);
                float totalW = barW * 5f + barGap * 4f;
                float bx = startX + (iconBox - totalW) / 2f;
                float bottomY = centerY + D(6);
                float[] heights = [D(38) / 10f, D(58) / 10f, D(80) / 10f, D(104) / 10f, D(128) / 10f];
                int bars = current.Bars ?? 0;

                for (int i = 0; i < 5; i++)
                {
                    float barAlpha;
                    float heightScale = 1f;
                    if (current.Connecting)
                    {
                        float w = (MathF.Cos(wavePhase - i * 0.72f) + 1f) * 0.5f;
                        barAlpha = 0.28f + 0.72f * w;
                        heightScale = 0.85f + 0.15f * w;
                    }
                    else
                    {
                        bool lit = i < bars;
                        barAlpha = lit ? 1f : 0.28f;
                    }
                    float bh = heights[i] * heightScale;
                    float x = bx + i * (barW + barGap);
                    float y = bottomY - bh;
                    using var barBrush = new SolidBrush(Color.FromArgb((int)MathF.Round(barAlpha * 255f), color));
                    using var barPath = PillBarPath(x, y, barW, bh);
                    g.FillPath(barBrush, barPath);
                }
            }

            TextRenderer.DrawText(g, label, Font, new Point(startX + iconBox + gap, centerY - textSize.Height / 2),
                color, TextFormatFlags.NoPadding);
        }
    }

    private static GraphicsPath PillBarPath(float x, float y, float w, float h)
    {
        float d = Math.Min(w, h);
        var path = new GraphicsPath();
        path.AddArc(x, y, d, d, 180, 180);
        path.AddArc(x, y + h - d, d, d, 0, 180);
        path.CloseFigure();
        return path;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) animTimer.Dispose();
        base.Dispose(disposing);
    }
}

internal static class PopupControls
{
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
