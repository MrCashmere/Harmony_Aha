using System.Drawing.Drawing2D;

namespace CommShare.Desktop;

internal sealed partial class QuickSettingsPanel
{
    private readonly SignalArtwork artwork = new();
    private readonly Bitmap phone = SignalArtwork.LoadGlyph("phone.png");
    private readonly Font caption = new(PopupTheme.Typeface, 9f);
    private readonly Font label = new(PopupTheme.Typeface, 10.5f);
    private readonly Font heading = new(PopupTheme.Typeface, 10.5f, FontStyle.Bold);
    private readonly Font number = new("Segoe UI Semibold", 10.5f);
    private readonly Font symbols = new("Segoe Fluent Icons", 12f);
    private PopupTheme theme = PopupTheme.Dark;
    private Color divider, footer;
    private Color ink => theme.Text;
    private Color muted => theme.Muted;
    private Color accent => theme.Accent;
    private Color activeInk => theme.IsDark ? Color.FromArgb(0, 25, 38) : Color.White;

    private int D(int dip) => (int)Math.Round(dip * layout.Dpi / 96d);
    private Rectangle Box(int x, int y, int w, int h) =>
        Rectangle.FromLTRB(D(x), D(y), D(x+w), D(y+h));

    internal void ApplyTheme(bool dark)
    {
        theme = dark ? PopupTheme.Dark with
        {
            Canvas = Color.FromArgb(37, 37, 37), Card = Color.FromArgb(50, 50, 50),
            Accent = Color.FromArgb(76, 194, 255), Text = Color.White, Muted = Color.FromArgb(209, 209, 209),
            WindowBorder = Color.FromArgb(82, 82, 82)
        } : PopupTheme.Light with
        {
            Canvas = Color.FromArgb(245, 245, 245), Accent = Color.FromArgb(0, 103, 192),
            WindowBorder = Color.FromArgb(207, 207, 207)
        };
        divider = dark ? Color.FromArgb(66, 66, 66) : Color.FromArgb(222, 222, 222);
        footer = dark ? Color.FromArgb(29, 29, 29) : Color.FromArgb(238, 238, 238);
        BackColor = theme.Canvas;
        PopupControls.ApplyWindowFrame(this, theme);
        Invalidate(true);
    }

    private static void TextAt(Graphics g, string text, Font font, Rectangle box, Color color, bool center = false) =>
        TextRenderer.DrawText(g, text, font, box, color, TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding |
            TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis |
            (center ? TextFormatFlags.HorizontalCenter : TextFormatFlags.Left));

    private void Fill(Graphics g, Rectangle rect, Color color, int radius)
    {
        using var brush = new SolidBrush(color);
        g.FillRoundedRectangle(brush, rect, new Size(D(2 * radius), D(2 * radius)));
    }

    private void Line(Graphics g, int x1, int x2, int y)
    {
        using var pen = new Pen(divider);
        g.DrawLine(pen, D(x1), D(y), D(x2), D(y));
    }

    private void Signal(Graphics g, Rectangle area, Color color)
    {
        var signal = state.Signal;
        // The firmware sprite reserves its first quarter for the radio and
        // activity marks. Center the remaining bars when neither is drawn.
        string? radio = state.Mobile || (expanded && state.Ready) ? signal.Radio : null;
        if (!state.Mobile && radio is null) area.Offset(-area.Width / 8, 0);
        artwork.Draw(g, area, color, signal.Bars ?? 0, radio, state.Mobile, signal.Activity);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(theme.Canvas);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        if (!expanded)
        {
            TextAt(g, "移动数据", caption, Box(6, 66, 108, 16), ink, true);
            TextAt(g, state.Caption, caption, Box(6, 82, 108, 16), muted, true);
            return;
        }
        TextAt(g, "移动数据", heading, Box(56, 0, 215, 52), ink);
        Line(g, 0, 360, 52);
        Fill(g, Box(12, 64, 336, 114), theme.Card, 6);
        PhoneAvatar.DrawGlyph(g, phone, Box(21, 77, 32, 32), muted);
        TextAt(g, state.Device.Length == 0 ? "通信共享" : state.Device, heading, Box(63, 72, 218, 21), ink);
        TextAt(g, state.Status, caption, Box(63, 94, 235, 18), muted);
        Signal(g, Box(306, 84, 28, 18), muted);
        Line(g, 24, 336, 122);
        void Usage(int column, string name, string value)
        {
            int x = 12 + column * 112;
            TextAt(g, name, caption, Box(x, 128, 112, 17), muted, true);
            TextAt(g, value, number, Box(x, 146, 112, 23), ink, true);
        }
        var bytes = state.Usage;
        Usage(0, !state.Started && bytes != null ? "上次流量" : "本次流量", bytes?.Total ?? "—");
        Usage(1, "上传", bytes.HasValue ? LinkUsage.Format(bytes.Value.Uploaded) : "—");
        Usage(2, "下载", bytes.HasValue ? LinkUsage.Format(bytes.Value.Downloaded) : "—");
    }

    private void DrawPart(Graphics g, Part part)
    {
        var rect = part.ClientRectangle;
        var action = part.Action;
        bool hot = part.Enabled && (part.Hovering || part.FocusedByKeyboard);
        g.Clear(theme.Canvas);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        Color color = part.Enabled ? ink : UiMotion.Lerp(theme.Canvas, ink, .45f);
        if (!expanded)
        {
            bool right = action == QuickAction.Details;
            var full = new Rectangle(right ? -D(48) : 0, 0, D(96), D(48));
            var face = state.Mobile ? accent : theme.Card;
            var icon = state.Mobile ? activeInk : color;
            if (hot) face = UiMotion.Lerp(face, icon, part.Pressed ? .13f : .07f);
            Fill(g, full, face, 5);
            using var border = new Pen(state.Mobile ? Color.FromArgb(24, activeInk) : divider);
            if (!state.Mobile) g.DrawRoundedRectangle(border,
                new Rectangle(full.X, 0, full.Width-1, full.Height-1), new Size(D(10), D(10)));
            if (right)
            {
                g.DrawLine(border, 0, 0, 0, rect.Height);
                TextAt(g, "\uE76C", symbols, rect, icon, true);
            }
            else Signal(g, Box(11, 15, 26, 18), icon);
            return;
        }
        if (action == QuickAction.StartStop)
        {
            g.Clear(hot ? UiMotion.Lerp(footer, ink, .05f) : footer);
            Line(g, 0, 360, 0);
            TextAt(g, part.Text, label, Box(24, 0, 312, 48), part.Enabled ? accent : color);
            return;
        }
        if (action == QuickAction.Toggle)
        {
            bool on = state.Mobile;
            float amount = UiMotion.EaseOutCubic(switchMotion.Progress);
            if (!on) amount = 1 - amount;
            var pill = Box(8, 10, 40, 20);
            var background = UiMotion.Lerp(theme.Canvas, accent, amount);
            if (hot) background = UiMotion.Lerp(background, ink, .07f);
            Fill(g, pill, background, 10);
            if (amount < 1)
            {
                using var outline = new Pen(UiMotion.Lerp(muted, accent, amount), D(1));
                g.DrawRoundedRectangle(outline, pill, new Size(D(20), D(20)));
            }
            using var knob = new SolidBrush(UiMotion.Lerp(color, activeInk, amount));
            g.FillEllipse(knob, Box(13 + (int)Math.Round(amount * 20) - (hot ? 1 : 0),
                hot ? 14 : 15, hot ? 12 : 10, hot ? 12 : 10));
            return;
        }
        if (action == QuickAction.Back)
        {
            if (hot) Fill(g, rect, theme.Card, 5);
            TextAt(g, "\uE72B", symbols, rect, ink, true);
            return;
        }
        bool selected = part.Enabled && action == state.Selected;
        if (selected || hot) Fill(g, rect, UiMotion.Lerp(theme.Canvas, ink, hot ? .09f : .06f), 5);
        if (selected)
        {
            Fill(g, new Rectangle(0, (rect.Height-D(18))/2, D(3), D(18)), accent, 1);
            TextAt(g, "\uE73E", symbols, new Rectangle(rect.Width-D(46), 0, D(46), rect.Height), accent, true);
        }
        var glyph = action switch { QuickAction.Wifi => "\uE701", QuickAction.Phone => "\uE8AB", _ => "\uE895" };
        TextAt(g, glyph, symbols, new Rectangle(D(10), 0, D(24), rect.Height), color, true);
        if (action == QuickAction.Automatic)
        {
            TextAt(g, part.Text, label, Box(46, 5, 240, 21), color);
            TextAt(g, "优先使用 Wi-Fi", caption, Box(46, 27, 240, 17), part.Enabled ? muted : color);
        }
        else TextAt(g, part.Text, label, new Rectangle(D(46), 0, D(240), rect.Height), color);
    }
}
