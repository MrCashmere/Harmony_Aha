using System.ComponentModel;
using System.Drawing.Drawing2D;

namespace CommShare.Desktop;

// Keep the current row next to the tray. Alternatives are ordinary buttons
// inside the popup, so dismissing a menu cannot replay the opening click.
internal sealed class DevicePicker : Panel
{
    private const int PageSize = 3;
    private readonly Bitmap phone = SignalArtwork.LoadGlyph("phone.png");
    private readonly Font nameFont = new(PopupTheme.Typeface, 9f, FontStyle.Bold);
    private readonly Font hintFont = new(PopupTheme.Typeface, 8.25f);
    private readonly PhoneRow current;
    private NearbyDevice[] options = [];
    private string? preferredAddress;
    private string placeholder = "正在搜索";
    private PopupTheme theme = PopupTheme.Current;
    private int page;
    private bool openAbove = true;

    internal NearbyDevice? SelectedItem { get; private set; }
    internal bool CanExpand => options.Length > 1;
    internal bool DroppedDown { get; private set; }
    internal int RowHeight => LogicalToDeviceUnits(PhoneAvatar.TopInset) + LogicalToDeviceUnits(PhoneAvatar.Side) +
        LogicalToDeviceUnits(PhoneAvatar.NameHeight) + LogicalToDeviceUnits(PhoneAvatar.CaptionHeight);
    internal Rectangle ToggleBounds => current.RectangleToScreen(current.ClientRectangle);
    internal event Action? SelectionChanged;
    internal event Action? ExpansionChanged;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool OpenAbove
    {
        get => openAbove;
        set { if (openAbove != value) { openAbove = value; PerformLayout(); Invalidate(true); } }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal PopupTheme Theme
    {
        set { theme = value; BackColor = value.Canvas; Invalidate(true); }
    }

    internal DevicePicker()
    {
        DoubleBuffered = true;
        TabStop = false;
        AccessibleRole = AccessibleRole.Grouping;
        AccessibleName = "附近的手机";
        Height = RowHeight;
        current = new PhoneRow(this);
        current.Click += (_, _) => Toggle();
        Controls.Add(current);
    }

    internal void SetOptions(NearbyDevice[] phones, string hint)
    {
        if (options.SequenceEqual(phones) && placeholder == hint) return;
        options = phones;
        placeholder = hint;
        var selected = phones.FirstOrDefault(p => p.Address == preferredAddress);
        if (selected == null && (phones.Length == 1 || phones.FirstOrDefault()?.AccountCandidate == true))
            selected = phones[0];
        SelectDevice(selected);
        if (!CanExpand) DroppedDown = false;
        Rebuild();
    }

    private void SelectDevice(NearbyDevice? device)
    {
        var previous = SelectedItem;
        SelectedItem = device;
        if (device != null) preferredAddress = device.Address;
        current.Bind(device, placeholder);
        current.Enabled = current.TabStop = CanExpand;
        current.AccessibleRole = CanExpand ? AccessibleRole.ComboBox : AccessibleRole.StaticText;
        if (previous != device) SelectionChanged?.Invoke();
    }

    internal void Toggle()
    {
        if (!CanExpand) return;
        DroppedDown = !DroppedDown;
        page = 0;
        current.Focus();
        Rebuild();
        ExpansionChanged?.Invoke();
    }

    internal void Collapse()
    {
        if (DroppedDown) Toggle();
    }

    private void Rebuild()
    {
        SuspendLayout();
        try
        {
            while (Controls.Count > 1) Controls[Controls.Count - 1].Dispose();
            if (DroppedDown)
            {
                var alternatives = options.Where(p => p.Address != SelectedItem?.Address).ToArray();
                bool paged = alternatives.Length > PageSize;
                if (page * PageSize >= alternatives.Length) page = 0;
                foreach (var phone in alternatives.Skip(page * PageSize).Take(PageSize))
                {
                    var row = new PhoneRow(this);
                    row.Bind(phone, "");
                    row.Click += (_, _) =>
                    {
                        if (options.FirstOrDefault(p => p.Address == phone.Address) is not { } selected) return;
                        SelectDevice(selected);
                        Collapse();
                    };
                    Controls.Add(row);
                }
                if (paged)
                {
                    var next = new PhoneRow(this) { Text = "更多手机", AccessibleName = "更多手机" };
                    next.Click += (_, _) =>
                    {
                        page++;
                        current.Focus();
                        Rebuild();
                        ExpansionChanged?.Invoke();
                    };
                    Controls.Add(next);
                }
            }
            Height = RowHeight * Controls.Count;
            current.AccessibleDescription = CanExpand
                ? DroppedDown ? "收起手机列表" : "展开手机列表" : current.Hint;
            Invalidate(true);
        }
        finally { ResumeLayout(true); }
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        for (int i = 0; i < Controls.Count; i++)
        {
            int position = openAbove ? Controls.Count - 1 - i : i;
            Controls[i].Bounds = new Rectangle(0, position * RowHeight, ClientSize.Width, RowHeight);
        }
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (!Visible && DroppedDown)
        {
            DroppedDown = false;
            page = 0;
            Rebuild();
        }
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (!CanExpand) return base.ProcessCmdKey(ref msg, keyData);
        if (keyData is Keys.F4 or (Keys.Alt | Keys.Down) or (Keys.Alt | Keys.Up))
        {
            Toggle();
            return true;
        }
        if (keyData is Keys.Up or Keys.Down)
        {
            bool opening = !DroppedDown;
            if (opening) Toggle();
            int index = Controls.Cast<Control>().ToList().FindIndex(c => c.Focused);
            int step = (keyData == Keys.Up) == openAbove ? 1 : -1;
            Controls[opening ? 1 : (index + step + Controls.Count) % Controls.Count].Focus();
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    private sealed class PhoneRow : Button
    {
        private readonly DevicePicker picker;
        private bool hovering;
        internal string Hint { get; private set; } = "";

        internal PhoneRow(DevicePicker picker)
        {
            this.picker = picker;
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            DoubleBuffered = true;
            Margin = Padding.Empty;
            Cursor = Cursors.Hand;
        }

        internal void Bind(NearbyDevice? device, string empty)
        {
            Text = device?.Name ?? "附近的手机";
            Hint = device == null ? empty : device.AccountCandidate ? "同账号手机" : "附近的手机";
            AccessibleName = Text + "，" + Hint;
            Invalidate();
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hovering = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hovering = false; Invalidate(); }
        protected override void OnPaint(PaintEventArgs e)
        {
            int D(int n) => LogicalToDeviceUnits(n);
            var g = e.Graphics;
            var theme = picker.theme;
            g.Clear(theme.Canvas);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            bool toggle = this == picker.current && picker.CanExpand;
            if (picker.CanExpand)
            {
                var fill = Focused && ShowFocusCues ? theme.Tint :
                    hovering ? UiMotion.Lerp(theme.Card, theme.Text, .06f) : theme.Card;
                using var brush = new SolidBrush(fill);
                g.FillRoundedRectangle(brush, new Rectangle(0, -Top, Width - 1, picker.Height - 1), new Size(D(20), D(20)));
                if (Top > 0)
                {
                    using var line = new Pen(theme.Border);
                    g.DrawLine(line, D(12), 0, Width - D(12), 0);
                }
            }
            const TextFormatFlags flags = TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.HorizontalCenter |
                TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis;
            if (Hint.Length == 0)
            {
                TextRenderer.DrawText(g, Text, picker.hintFont, ClientRectangle, theme.Accent, flags);
                return;
            }
            int top = D(PhoneAvatar.TopInset), side = D(PhoneAvatar.Side), nameHeight = D(PhoneAvatar.NameHeight);
            PhoneAvatar.DrawGlyph(g, picker.phone, new Rectangle((Width - side) / 2, top, side, side), theme.Muted);
            // Reserve equal insets so the trailing chevron cannot displace the name.
            int x = picker.CanExpand ? D(26) : 0, w = Math.Max(1, Width - 2 * x);
            TextRenderer.DrawText(g, Text, picker.nameFont, new Rectangle(x, top + side, w, nameHeight), theme.Text, flags);
            TextRenderer.DrawText(g, Hint, picker.hintFont, new Rectangle(x, top + side + nameHeight, w, D(PhoneAvatar.CaptionHeight)), theme.Muted, flags);
            if (!toggle) return;
            int cx = Width - D(16), mid = Height / 2, dy = picker.DroppedDown ? -D(2) : D(2);
            using var pen = new Pen(theme.Muted, 1.4f * DeviceDpi / 96f)
                { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            g.DrawLines(pen, new Point[] { new(cx - D(4), mid - dy), new(cx, mid + dy), new(cx + D(4), mid - dy) });
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { phone.Dispose(); nameFont.Dispose(); hintFont.Dispose(); }
        base.Dispose(disposing);
    }
}
