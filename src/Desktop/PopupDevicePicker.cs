using System.ComponentModel;
using System.Drawing.Drawing2D;

namespace CommShare.Desktop;

internal sealed class DevicePicker : Button
{
    private readonly ContextMenuStrip menu = new() { ShowImageMargin = false, ShowCheckMargin = true };
    private readonly Font tagFont = new(PopupTheme.Typeface, 7.5f);
    private NearbyDevice[] options = [];
    private string? preferredAddress;
    private PopupTheme theme = PopupTheme.Current;
    private bool hovering;
    internal NearbyDevice? SelectedItem { get; private set; }
    internal bool DroppedDown => menu.Visible;
    internal event Action? SelectionChanged;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal PopupTheme Theme
    {
        set
        {
            theme = value;
            menu.BackColor = value.Card;
            menu.ForeColor = value.Text;
            menu.Renderer = new PopupMenuRenderer(value);
            Invalidate();
        }
    }

    internal DevicePicker()
    {
        AccessibleRole = AccessibleRole.ComboBox;
        AccessibleName = "附近的华为手机";
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        DoubleBuffered = true;
        Font = new Font(PopupTheme.Typeface, 9f);
        Height = LogicalToDeviceUnits(32);
        Cursor = Cursors.Hand;
        menu.Closed += (_, _) => Invalidate();
        menu.Opened += (_, _) =>
        {
            PopupControls.ApplyWindowFrame(menu, theme, smallCorners: true);
            Invalidate();
        };
    }

    internal void SetOptions(NearbyDevice[] phones, string placeholder)
    {
        if (options.SequenceEqual(phones) && (phones.Length != 0 || Text == placeholder)) return;
        options = phones;
        if (menu.Visible && menu.Items.OfType<Choice>().Any(item => !phones.Contains(item.Phone))) menu.Close();
        var selected = phones.FirstOrDefault(p => p.Address == preferredAddress);
        if (selected == null && (phones.Length == 1 || phones.FirstOrDefault()?.AccountCandidate == true))
            selected = phones[0];
        Enabled = phones.Length > 0;
        SelectDevice(selected, placeholder);
    }

    private void SelectDevice(NearbyDevice? device, string placeholder = "请选择手机")
    {
        SelectedItem = device;
        if (device != null) preferredAddress = device.Address;
        Text = device?.Name ?? placeholder;
        AccessibleDescription = device?.ToString() ?? placeholder;
        SelectionChanged?.Invoke();
        Invalidate();
    }

    protected override void OnClick(EventArgs e)
    {
        base.OnClick(e);
        if (!Enabled || options.Length == 0) return;
        if (menu.Visible) { menu.Close(); return; }
        while (menu.Items.Count > 0) menu.Items[0].Dispose();
        int padding = LogicalToDeviceUnits(4);
        menu.Padding = new Padding(0, padding, 0, padding);
        menu.Font = Font;
        menu.MinimumSize = new Size(Width, 0);
        menu.MaximumSize = new Size(Width, 0);
        foreach (var device in options)
        {
            var item = new Choice(this, device)
            {
                Checked = device.Address == SelectedItem?.Address,
                AutoSize = false, Size = new Size(Width, LogicalToDeviceUnits(33)),
                AccessibleName = device.ToString()
            };
            item.Click += (_, _) =>
            {
                if (options.FirstOrDefault(p => p.Address == device.Address) is { } current) SelectDevice(current);
            };
            menu.Items.Add(item);
        }
        menu.Show(this, new Point(0, -padding), ToolStripDropDownDirection.AboveRight);
        foreach (ToolStripMenuItem item in menu.Items)
            if (item.Checked) { item.Select(); break; }
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData is Keys.F4 or (Keys.Alt | Keys.Down) or Keys.Down or Keys.Up)
        {
            PerformClick();
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hovering = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hovering = false; Invalidate(); }
    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (!Visible && menu.Visible) menu.Close();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(theme.Canvas);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        int D(int n) => LogicalToDeviceUnits(n);
        var rect = new Rectangle(0, 0, Width - 1, Height - 1);
        var corners = new Size(D(20), D(20));
        using var fill = new SolidBrush(hovering && Enabled ? UiMotion.Lerp(theme.Card, theme.Tint, .32f) : theme.Card);
        g.FillRoundedRectangle(fill, rect, corners);
        bool active = menu.Visible || Focused && ShowFocusCues;
        using var border = new Pen(active ? theme.Accent : theme.Border, active ? D(1) : 1);
        g.DrawRoundedRectangle(border, rect, corners);
        DrawLabel(g, Text, SelectedItem, Width, Height, theme.Text);
        if (!Enabled) return;
        int cx = Width - D(16), mid = Height / 2, dy = menu.Visible ? -D(2) : D(2);
        using var pen = new Pen(active ? theme.Accent : theme.Muted, 1.45f * DeviceDpi / 96f)
            { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        g.DrawLines(pen, new Point[] { new(cx - D(4), mid - dy), new(cx, mid + dy), new(cx + D(4), mid - dy) });
    }

    private void DrawLabel(Graphics g, string name, NearbyDevice? device, int width, int height, Color ink)
    {
        int D(int n) => LogicalToDeviceUnits(n);
        int x = D(11), mid = height / 2;
        const TextFormatFlags flags = TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding |
            TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis;
        if (device?.AccountCandidate == true)
        {
            var tag = new Rectangle(x, mid - D(9), D(42), D(18));
            using var tint = new SolidBrush(theme.Tint);
            g.FillRoundedRectangle(tint, tag, new Size(D(10), D(10)));
            TextRenderer.DrawText(g, "同账号", tagFont, tag, theme.Accent, flags | TextFormatFlags.HorizontalCenter);
            x = tag.Right + D(7);
        }
        TextRenderer.DrawText(g, name, Font, new Rectangle(x, 0, Math.Max(0, width - x - D(30)), height),
            device == null ? theme.Muted : ink, flags);
    }

    private sealed class Choice(DevicePicker picker, NearbyDevice device) : ToolStripMenuItem(device.Name)
    {
        internal NearbyDevice Phone => device;
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            var theme = picker.theme;
            int D(int n) => picker.LogicalToDeviceUnits(n);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (Selected)
            {
                using var hover = new SolidBrush(UiMotion.Lerp(theme.Card, theme.Tint, .52f));
                g.FillRoundedRectangle(hover, new Rectangle(D(4), 0, Width - D(8), Height), new Size(D(14), D(14)));
            }
            picker.DrawLabel(g, device.Name, device, Width, Height, Checked ? theme.Accent : theme.Text);
            if (!Checked) return;
            int x = Width - D(16), y = Height / 2;
            using var pen = new Pen(theme.Accent, 1.6f * picker.DeviceDpi / 96f)
                { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            g.DrawLines(pen, new Point[] { new(x - D(5), y), new(x - D(1), y + D(4)), new(x + D(6), y - D(4)) });
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { menu.Dispose(); tagFont.Dispose(); }
        base.Dispose(disposing);
    }
}
