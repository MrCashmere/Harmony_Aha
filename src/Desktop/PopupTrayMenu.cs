using System.ComponentModel;
using System.Drawing.Drawing2D;

namespace CommShare.Desktop;

// Keep the native context menu for focus, dismissal and keyboard navigation.
// Each setting is a single checkable menu item, including its switch.
internal sealed class TrayMenu : ContextMenuStrip
{
    private enum Kind { Open, Setting, Exit }
    private readonly Font labelFont = new(PopupTheme.Typeface, 9f);
    private readonly Bitmap exitGlyph = SignalArtwork.LoadGlyph("exit.png");
    private PopupTheme theme = PopupTheme.Current;
    private Icon? logo;
    internal readonly ToolStripMenuItem OpenPanel = new Row("打开通信共享", Kind.Open);
    internal readonly ToolStripMenuItem Offline = new Row("无网时连接已配对手机", Kind.Setting);
    internal readonly ToolStripMenuItem Account = new Row("同账号自动连接", Kind.Setting);
    internal readonly ToolStripMenuItem Login = new Row("登录后自动连接", Kind.Setting);
    internal readonly ToolStripMenuItem Quit = new Row("退出", Kind.Exit);

    internal TrayMenu()
    {
        DropShadowEnabled = false;
        ShowImageMargin = ShowCheckMargin = false;
        Font = labelFont;
        Offline.ToolTipText = "开盖、唤醒或断网时自动连接，可能使用手机流量。与同账号自动连接二选一。";
        Items.AddRange(new ToolStripItem[] { OpenPanel, new ToolStripSeparator(), Offline, Account, Login,
            new ToolStripSeparator(), Quit });
        ApplyTheme(theme);
        MeasureRows();
    }

    internal void SetState(AutoConnectMode mode, bool paired, bool atLogin)
    {
        Offline.Checked = mode == AutoConnectMode.Offline;
        Offline.Enabled = paired || Offline.Checked;
        Account.Checked = mode == AutoConnectMode.SameAccount;
        Login.Text = Offline.Checked ? "登录后自动启动" : "登录后自动连接";
        Login.Checked = atLogin;
        Login.Enabled = paired || atLogin;
    }

    internal void ApplyTheme(PopupTheme colors)
    {
        theme = colors;
        BackColor = UiMotion.Lerp(theme.Canvas, theme.Card, theme.IsDark ? .32f : .94f);
        ForeColor = theme.Text;
        Renderer = new PopupMenuRenderer(theme);
        PopupControls.ApplyWindowFrame(this, colors);
        Invalidate();
    }

    protected override void OnOpening(CancelEventArgs e)
    {
        base.OnOpening(e);
        if (!e.Cancel) MeasureRows();
    }

    private void MeasureRows()
    {
        int D(int n) => LogicalToDeviceUnits(n);
        if (logo?.Width == D(16)) return;
        logo?.Dispose();
        logo = SignalArtwork.TrayIcon(new Size(D(16), D(16)));
        int label = TextRenderer.MeasureText(Offline.Text, Font, Size.Empty, TextFormatFlags.NoPadding).Width;
        int width = Math.Max(D(188), label + D(68));
        int height = Math.Max(D(30), Font.Height + D(8));
        SuspendLayout();
        Padding = new Padding(0, D(4), 0, D(4));
        MinimumSize = MaximumSize = new Size(width, 0);
        foreach (ToolStripItem item in Items)
        {
            item.AutoSize = false;
            item.Margin = item.Padding = Padding.Empty;
            item.Size = new Size(width, item is ToolStripSeparator ? D(7) : height);
        }
        ResumeLayout();
    }

    private sealed class Row(string title, Kind kind) : ToolStripMenuItem(title)
    {
        protected override void OnPaint(PaintEventArgs e)
        {
            if (Owner is not TrayMenu menu) return;
            int D(int n) => menu.LogicalToDeviceUnits(n);
            var theme = menu.theme;
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int x = D(14), middle = Height / 2;
            var ink = Enabled ? theme.Text : UiMotion.Lerp(menu.BackColor, theme.Text, .53f);
            var label = Enabled && Selected ? theme.Accent : ink;
            if (kind == Kind.Setting)
                DrawSwitch(g, menu, Width - x, middle, ink);
            else
            {
                if (kind == Kind.Open && menu.logo is { } icon)
                    g.DrawIconUnstretched(icon, new Rectangle(x, middle - icon.Height / 2, icon.Width, icon.Height));
                if (kind == Kind.Exit)
                {
                    int edge = D(18);
                    var area = new Rectangle(x + D(8) - edge / 2, middle - edge / 2, edge, edge);
                    PopupControls.DrawTinted(g, menu.exitGlyph, area, label);
                }
                x += D(24);
            }
            int right = Width - D(kind == Kind.Setting ? 50 : 14);
            TextRenderer.DrawText(g, Text, Font, new Rectangle(x, 0, right - x, Height), label,
                TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine |
                TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }

        private void DrawSwitch(Graphics g, TrayMenu menu, int right, int mid, Color ink)
        {
            int D(int n) => menu.LogicalToDeviceUnits(n);
            int h = D(16), w = D(28), diameter = D(10);
            var track = new Rectangle(right - w, mid - h / 2, w, h);
            var off = UiMotion.Lerp(menu.BackColor, ink, Enabled ? .71f : .74f);
            if (Checked)
            {
                using var fill = new SolidBrush(menu.theme.Accent);
                g.FillRoundedRectangle(fill, track, new Size(h, h));
            }
            else
            {
                float stroke = menu.DeviceDpi / 96f;
                using var edge = new Pen(off, stroke);
                var outline = RectangleF.Inflate(track, -stroke / 2, -stroke / 2);
                g.DrawRoundedRectangle(edge, outline, new SizeF(outline.Height, outline.Height));
            }
            int inset = (h - diameter) / 2;
            using var knob = new SolidBrush(Checked ? menu.BackColor : off);
            g.FillEllipse(knob, Checked ? right - inset - diameter : track.X + inset,
                mid - diameter / 2, diameter, diameter);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { logo?.Dispose(); exitGlyph.Dispose(); labelFont.Dispose(); }
        base.Dispose(disposing);
    }
}
