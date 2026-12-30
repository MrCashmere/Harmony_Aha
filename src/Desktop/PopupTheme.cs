using System.ComponentModel;
using System.Drawing.Drawing2D;
using Microsoft.Win32;

namespace CommShare.Desktop;

internal enum ButtonTone { Primary, Secondary, StopAction, Danger }

internal static class UiMotion
{
    private const uint GetClientAreaAnimation = 0x1042;
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    private static extern bool SystemParametersInfo(uint action, uint parameter, out int value, uint flags);

    internal static bool Enabled => SystemInformation.UIEffectsEnabled &&
        SystemParametersInfo(GetClientAreaAnimation, 0, out int animate, 0) && animate != 0;

    internal static float EaseOutCubic(float t)
    {
        float clamped = Math.Clamp(t, 0f, 1f);
        float inv = 1f - clamped;
        return 1f - inv * inv * inv;
    }

    internal static bool StepTowards(ref float current, float target, float step)
    {
        if (!Enabled || MathF.Abs(target - current) <= step)
        {
            bool changed = current != target;
            current = target;
            return changed;
        }
        current += current < target ? step : -step;
        return true;
    }

    internal static Color Lerp(Color a, Color b, float t)
    {
        float k = Math.Clamp(t, 0f, 1f);
        return Color.FromArgb(
            (int)MathF.Round(a.A + (b.A - a.A) * k),
            (int)MathF.Round(a.R + (b.R - a.R) * k),
            (int)MathF.Round(a.G + (b.G - a.G) * k),
            (int)MathF.Round(a.B + (b.B - a.B) * k));
    }

    internal static Color BlendOver(Color backdrop, Color overlay)
    {
        if (overlay.A >= 255) return overlay;
        if (overlay.A <= 0) return backdrop;
        float a = overlay.A / 255f;
        float inv = 1f - a;
        return Color.FromArgb(255,
            (int)MathF.Round(overlay.R * a + backdrop.R * inv),
            (int)MathF.Round(overlay.G * a + backdrop.G * inv),
            (int)MathF.Round(overlay.B * a + backdrop.B * inv));
    }
}

internal sealed record PopupTheme(
    Color Canvas, Color Card, Color Text, Color Muted, Color Tint, Color Accent,
    Color Primary, Color OnPrimary, Color Secondary, Color Success, Color Warning, Color Danger,
    bool IsDark, Color Border,
    Color DangerTint, Color DangerText, Color WindowBorder)
{
    internal static readonly string Typeface = ResolveTypeface();

    private static string ResolveTypeface()
    {
        using var font = new Font("HarmonyOS Sans SC", 10f);
        return font.Name == "HarmonyOS Sans SC" ? font.Name : "Microsoft YaHei UI";
    }

    private static Color Rgb(int rgb) => Color.FromArgb(255, Color.FromArgb(rgb));

    internal static readonly PopupTheme Light = new(
        Canvas: Rgb(0xF1F3F5), Card: Color.White, Text: Rgb(0x191919), Muted: Rgb(0x606269),
        Tint: Rgb(0xDAE6FF), Accent: Rgb(0x0A59F7), Primary: Rgb(0x0A59F7), OnPrimary: Color.White,
        Secondary: Rgb(0xE4E7EB), Success: Rgb(0x20A85A), Warning: Rgb(0x995100), Danger: Rgb(0xC42B1C),
        IsDark: false, Border: Color.FromArgb(25, 0, 0, 0),
        DangerTint: Color.FromArgb(26, 196, 43, 28), DangerText: Rgb(0xC42B1C), WindowBorder: Rgb(0xDCDFE4));

    internal static readonly PopupTheme Dark = new(
        Canvas: Rgb(0x1C1F24), Card: Rgb(0x31353B), Text: Rgb(0xF3F4F6), Muted: Rgb(0xB3B8C2),
        Tint: Rgb(0x21385C), Accent: Rgb(0x8EB9FF), Primary: Rgb(0x2461DE), OnPrimary: Color.White,
        Secondary: Rgb(0x32363E), Success: Rgb(0x5CDA91), Warning: Rgb(0xFFBE48), Danger: Rgb(0xFF8283),
        IsDark: true, Border: Color.FromArgb(32, 255, 255, 255),
        DangerTint: Color.FromArgb(42, 255, 107, 107), DangerText: Rgb(0xFF8B8B), WindowBorder: Rgb(0x363940));

    internal static PopupTheme Current => Registry.GetValue(
        @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
        "AppsUseLightTheme", 1) is 0 ? Dark : Light;
}

internal sealed class CapsuleButton : Button
{
    private readonly System.Windows.Forms.Timer anim = new() { Interval = 16 };
    private bool hovering, pressed;
    private float hoverAnim, pressAnim;
    private ButtonTone tone = ButtonTone.Primary;
    private PopupTheme theme = PopupTheme.Dark;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal ButtonTone Tone
    {
        get => tone;
        set { if (tone != value) { tone = value; Invalidate(); } }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal PopupTheme Theme
    {
        get => theme;
        set { if (theme != value) { theme = value; Invalidate(); } }
    }

    internal CapsuleButton(string label, ButtonTone initialTone = ButtonTone.Primary)
    {
        tone = initialTone;
        Text = label;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        Cursor = Cursors.Hand;
        Dock = DockStyle.Fill;
        Font = new Font(PopupTheme.Typeface, 10.5f);
        MinimumSize = LogicalToDeviceUnits(new Size(84, 40));
        Margin = Padding.Empty;
        DoubleBuffered = true;
        anim.Tick += (_, _) => StepAnimation();
    }

    private void KickAnimation()
    {
        if (!UiMotion.Enabled)
        {
            hoverAnim = hovering ? 1f : 0f;
            pressAnim = pressed ? 1f : 0f;
            anim.Stop();
            Invalidate();
            return;
        }
        if (!anim.Enabled) anim.Start();
    }

    private void StepAnimation()
    {
        bool moving = UiMotion.StepTowards(ref hoverAnim, hovering ? 1f : 0f, 0.16f);
        moving |= UiMotion.StepTowards(ref pressAnim, pressed ? 1f : 0f, 0.28f);
        Invalidate();
        if (!moving) anim.Stop();
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (!Visible)
        {
            anim.Stop();
            hovering = pressed = false;
            hoverAnim = pressAnim = 0f;
        }
    }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hovering = true; KickAnimation(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hovering = false; pressed = false; KickAnimation(); }
    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); pressed = e.Button == MouseButtons.Left; KickAnimation(); }
    protected override void OnMouseCaptureChanged(EventArgs e) { base.OnMouseCaptureChanged(e); pressed = false; KickAnimation(); }
    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); pressed = false; KickAnimation(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var surface = Parent?.BackColor ?? theme.Card;
        g.Clear(surface);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        float hEase = UiMotion.EaseOutCubic(hoverAnim);
        float pEase = UiMotion.EaseOutCubic(pressAnim);
        int inset = pEase > 0.05f ? Math.Max(1, (int)MathF.Round(LogicalToDeviceUnits(1) * pEase)) : 0;
        var rect = new Rectangle(inset, inset, Math.Max(2, Width - 1 - inset * 2), Math.Max(2, Height - 1 - inset * 2));
        int corner = Math.Min(rect.Width, rect.Height);
        var radius = new Size(corner, corner);

        Color baseFill, hoverFill, fg, hoverFg, borderColor;
        switch (tone)
        {
            case ButtonTone.Primary:
                baseFill = theme.Primary;
                hoverFill = UiMotion.BlendOver(baseFill, Color.FromArgb(theme.IsDark ? 28 : 24, theme.IsDark ? Color.White : Color.Black));
                fg = hoverFg = theme.OnPrimary;
                borderColor = Color.Transparent;
                break;
            case ButtonTone.Danger:
                baseFill = theme.Danger;
                hoverFill = UiMotion.BlendOver(baseFill, Color.FromArgb(24, Color.Black));
                fg = hoverFg = theme.IsDark ? theme.Canvas : Color.White;
                borderColor = Color.Transparent;
                break;
            case ButtonTone.StopAction:
                baseFill = theme.Secondary;
                hoverFill = UiMotion.BlendOver(theme.Card, theme.DangerTint);
                fg = theme.Text;
                hoverFg = theme.DangerText;
                borderColor = Color.Transparent;
                break;
            default: // Secondary
                baseFill = theme.Secondary;
                hoverFill = UiMotion.BlendOver(baseFill, Color.FromArgb(theme.IsDark ? 18 : 14, theme.Text));
                fg = theme.Text;
                hoverFg = theme.Text;
                borderColor = theme.Border;
                break;
        }

        Color fillColor = Enabled ? UiMotion.Lerp(baseFill, hoverFill, hEase) : UiMotion.Lerp(baseFill, surface, 0.52f);
        if (Enabled && pEase > 0.01f)
            fillColor = UiMotion.BlendOver(fillColor, Color.FromArgb((int)(28 * pEase), theme.IsDark ? Color.Black : theme.Text));
        Color textColor = Enabled ? UiMotion.Lerp(fg, hoverFg, hEase) : theme.Muted;

        using (var fill = new SolidBrush(fillColor))
            g.FillRoundedRectangle(fill, rect, radius);
        if (borderColor.A > 0)
        {
            using var pen = new Pen(borderColor, 1f);
            g.DrawRoundedRectangle(pen, rect, radius);
        }
        if (Focused && ShowFocusCues)
        {
            var focusRect = Rectangle.Inflate(rect, -LogicalToDeviceUnits(2), -LogicalToDeviceUnits(2));
            int fCorner = Math.Max(4, corner - LogicalToDeviceUnits(4));
            using var outline = new Pen(Color.FromArgb(165, textColor), Math.Max(1f, LogicalToDeviceUnits(1)));
            g.DrawRoundedRectangle(outline, focusRect, new Size(fCorner, fCorner));
        }

        TextRenderer.DrawText(g, Text, Font, rect, textColor,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) anim.Dispose();
        base.Dispose(disposing);
    }
}

internal sealed class ActionChip : Control
{
    private readonly System.Windows.Forms.Timer anim = new() { Interval = 16 };
    private bool hovering, pressed;
    private float hoverAnim;
    private PopupTheme theme = PopupTheme.Dark;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal PopupTheme Theme
    {
        get => theme;
        set { if (theme != value) { theme = value; Invalidate(); } }
    }

    internal ActionChip(string label)
    {
        Text = label;
        Cursor = Cursors.Hand;
        DoubleBuffered = true;
        TabStop = true;
        AccessibleRole = AccessibleRole.PushButton;
        Font = new Font("Microsoft YaHei UI", 8.25f, FontStyle.Regular);
        Margin = Padding.Empty;
        anim.Tick += (_, _) => Step();
        UpdateSize();
    }

    private void UpdateSize()
    {
        var text = TextRenderer.MeasureText(Text, Font, Size.Empty, TextFormatFlags.NoPadding);
        Size = new Size(text.Width + LogicalToDeviceUnits(16), Math.Max(text.Height + LogicalToDeviceUnits(8), LogicalToDeviceUnits(24)));
    }

    protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); UpdateSize(); Invalidate(); }
    protected override void OnDpiChangedAfterParent(EventArgs e) { base.OnDpiChangedAfterParent(e); UpdateSize(); Invalidate(); }

    private void Kick()
    {
        if (!UiMotion.Enabled)
        {
            hoverAnim = hovering ? 1f : 0f;
            anim.Stop();
            Invalidate();
            return;
        }
        if (!anim.Enabled) anim.Start();
    }

    private void Step()
    {
        bool moving = UiMotion.StepTowards(ref hoverAnim, hovering ? 1f : 0f, 0.18f);
        Invalidate();
        if (!moving) anim.Stop();
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (!Visible) { anim.Stop(); hovering = pressed = false; hoverAnim = 0f; }
    }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hovering = true; Kick(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hovering = false; pressed = false; Kick(); }
    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (e.Button == MouseButtons.Left) { pressed = true; Invalidate(); } }
    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); if (pressed) { pressed = false; Invalidate(); } }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode is Keys.Enter or Keys.Space) { e.Handled = true; OnClick(EventArgs.Empty); }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(theme.Canvas);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float ease = UiMotion.EaseOutCubic(hoverAnim);
        var rect = new Rectangle(0, 0, Math.Max(2, Width - 1), Math.Max(2, Height - 1));
        int corner = Math.Min(LogicalToDeviceUnits(7) * 2, Math.Min(rect.Width, rect.Height));
        if (ease > 0.01f || pressed)
        {
            int alpha = (int)MathF.Round((pressed ? 230 : 185) * Math.Max(ease, pressed ? 1f : 0f));
            using var fill = new SolidBrush(Color.FromArgb(alpha, theme.Tint));
            g.FillRoundedRectangle(fill, rect, new Size(corner, corner));
        }
        if (Focused && ShowFocusCues)
        {
            using var pen = new Pen(theme.Accent, 1f);
            g.DrawRoundedRectangle(pen, rect, new Size(corner, corner));
        }
        var color = UiMotion.Lerp(theme.Muted, theme.Accent, ease);
        TextRenderer.DrawText(g, Text, Font, ClientRectangle, color,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) anim.Dispose();
        base.Dispose(disposing);
    }
}

internal sealed class PopupMenuRenderer(PopupTheme theme) : ToolStripProfessionalRenderer
{
    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e) => e.Graphics.Clear(theme.Card);
    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
        using var pen = new Pen(theme.Border, 1f);
        e.Graphics.DrawRectangle(pen, 0, 0, e.AffectedBounds.Width - 1, e.AffectedBounds.Height - 1);
    }
    protected override void OnRenderImageMargin(ToolStripRenderEventArgs e) { }
    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        var r = e.ImageRectangle;
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var pen = new Pen(theme.Accent, Math.Max(1.6f, r.Height * .12f))
        { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        e.Graphics.DrawLines(pen, new PointF[]
        {
            new(r.X + .16f * r.Width, r.Y + .52f * r.Height),
            new(r.X + .40f * r.Width, r.Y + .76f * r.Height),
            new(r.X + .86f * r.Width, r.Y + .24f * r.Height)
        });
    }
    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        if (!e.Item.Selected || e.ToolStrip is null) return;
        using var fill = new SolidBrush(theme.Tint);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var radius = e.ToolStrip.LogicalToDeviceUnits(12);
        e.Graphics.FillRoundedRectangle(fill, new Rectangle(3, 1, e.Item.Width - 6, e.Item.Height - 2), new Size(radius, radius));
    }
    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = !e.Item.Enabled ? theme.Muted : e.Item.Selected ? theme.Accent : theme.Text;
        base.OnRenderItemText(e);
    }
}
