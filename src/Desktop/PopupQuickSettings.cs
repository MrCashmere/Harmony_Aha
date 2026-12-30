using Microsoft.Win32;

namespace CommShare.Desktop;

// This window belongs to CommShare. It never replaces, reparents or covers a
// Windows quick action, and it never takes focus away from the open flyout.
internal sealed partial class QuickSettingsPanel : Form
{
    private readonly Action<QuickAction> execute;
    private readonly Action<QuickDock> remember;
    private readonly Part toggle, details, back, automatic, wifi, mobile, startStop;
    private readonly RowTransition switchMotion;
    private readonly System.Windows.Forms.Timer slide = new() { Interval = 15 };
    private Point slideFrom, slideTo;
    private long slideStarted;
    private QuickPanelLayout layout;
    private QuickPanelState state = QuickPanelState.Empty;
    private QuickDock preferred;
    private bool expanded;
    private Point? down;
    private Point original;
    private bool dragging;

    internal QuickSettingsPanel(QuickDock position, Action<QuickDock> save, Action<QuickAction> request)
    {
        preferred = position;
        remember = save;
        execute = request;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        TopMost = true;
        DoubleBuffered = true;
        Text = "通信共享 · 移动数据";
        Part Add(QuickAction action, string text)
        {
            var part = new Part(this, action, text);
            Controls.Add(part);
            return part;
        }
        toggle = Add(QuickAction.Toggle, "移动数据");
        switchMotion = new RowTransition(toggle);
        slide.Tick += (_, _) =>
        {
            float t = UiMotion.EaseOutCubic((Environment.TickCount64 - slideStarted) / 130f);
            Location = new Point((int)Math.Round(slideFrom.X + (slideTo.X - slideFrom.X) * t),
                (int)Math.Round(slideFrom.Y + (slideTo.Y - slideFrom.Y) * t));
            if (t >= 1) slide.Stop();
        };
        details = Add(QuickAction.Details, "移动数据详情");
        back = Add(QuickAction.Back, "返回");
        automatic = Add(QuickAction.Automatic, "自动切换");
        wifi = Add(QuickAction.Wifi, "Wi-Fi");
        mobile = Add(QuickAction.Phone, "移动数据");
        startStop = Add(QuickAction.StartStop, "开始共享");
        toggle.AccessibleRole = AccessibleRole.CheckButton;
        automatic.AccessibleDescription = "优先使用 Wi-Fi";
        foreach (var route in new[] {automatic, wifi, mobile}) route.AccessibleRole = AccessibleRole.RadioButton;
        ApplyTheme(IsDark());
    }

    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x08000080; // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
            return cp;
        }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x21) { m.Result = 3; return; } // WM_MOUSEACTIVATE: MA_NOACTIVATE
        base.WndProc(ref m);
    }

    private static bool IsDark() => Registry.GetValue(
        @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
        "SystemUsesLightTheme", 1) is 0;

    internal void RefreshTheme()
    {
        bool dark = IsDark();
        if (dark != theme.IsDark) ApplyTheme(dark);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        PopupControls.ApplyWindowFrame(this, theme);
    }

    internal bool Expanded => expanded;
    internal bool Moving => down != null;
    internal QuickDock DockedAt => preferred;

    internal void Present(QuickPanelLayout anchor, QuickPanelState snapshot)
    {
        if (IsDisposed) return;
        bool reposition = layout != anchor || !Visible;
        layout = anchor;
        if (state != snapshot || reposition)
        {
            bool trafficOnly = !reposition && state with
            {
                Usage = snapshot.Usage, Signal = snapshot.Signal
            } == snapshot && state.Mobile == snapshot.Mobile && state.Signal.Network == snapshot.Signal.Network;
            if (expanded && state.Mobile != snapshot.Mobile) switchMotion.Start();
            state = snapshot;
            if (reposition && !Place(expanded)) { Dismiss(); return; }
            if (trafficOnly)
            {
                if (expanded)
                {
                    Describe();
                    Invalidate(Box(12, 64, 336, 114));
                }
                else toggle.Invalidate();
            }
            else RefreshParts();
        }
        if (!Visible) Show();
    }

    internal void Dismiss()
    {
        slide.Stop();
        switchMotion.Finish();
        down = null;
        dragging = expanded = false;
        if (Visible) Hide();
    }

    private void SlideTo(Point target)
    {
        slide.Stop();
        if (Location == target || !UiMotion.Enabled) { Location = target; return; }
        slideFrom = Location;
        slideTo = target;
        slideStarted = Environment.TickCount64;
        slide.Start();
    }

    private bool Place(bool showDetails)
    {
        var destination = layout.Place(preferred, showDetails);
        if (destination.Bounds.IsEmpty) return false;
        slide.Stop();
        switchMotion.Finish();
        expanded = showDetails;
        SuspendLayout();
        try
        {
            Bounds = destination.Bounds;
            if (!Visible && UiMotion.Enabled)
            {
                // Stay in the gap during entrance, without resizing any control.
                if (Bottom < layout.Panel.Top) Top += D(4);
                else Left += Right < layout.Panel.Left ? D(4) : -D(4);
                SlideTo(destination.Bounds.Location);
            }
            toggle.Bounds = expanded ? Box(292, 6, 56, 40) : Box(12, 12, 48, 48);
            details.Bounds = Box(60, 12, 48, 48);
            back.Bounds = Box(10, 6, 40, 40);
            automatic.Bounds = Box(12, 184, 336, 52);
            wifi.Bounds = Box(12, 240, 336, 44);
            mobile.Bounds = Box(12, 288, 336, 44);
            startStop.Bounds = Box(0, 338, 360, 48);
            details.Visible = !expanded;
            back.Visible = automatic.Visible = wifi.Visible = mobile.Visible = startStop.Visible = expanded;
        }
        finally { ResumeLayout(false); }
        return true;
    }

    private void RefreshParts()
    {
        toggle.Enabled = startStop.Enabled = !state.Busy;
        automatic.Enabled = mobile.Enabled = state.Ready && !state.Busy;
        wifi.Enabled = automatic.Enabled && state.WifiAvailable;
        toggle.AccessibleName = state.ToggleName;
        toggle.AccessibleDescription = state.Caption;
        startStop.Text = startStop.AccessibleName = state.Connecting ? "取消连接" :
            state.Started ? "停止共享" : state.NeedsPairing ? "配对手机" : "开始共享";
        Describe();
        Invalidate(true);
    }

    private void Describe()
    {
        AccessibleDescription = expanded && state.Usage is { } volume
            ? $"{state.Device}，{state.Status}，上传 {LinkUsage.Format(volume.Uploaded)}，下载 {LinkUsage.Format(volume.Downloaded)}"
            : state.Status;
    }

    private void InvokePart(QuickAction action)
    {
        if (action is QuickAction.Details or QuickAction.Back)
        {
            if (Place(action == QuickAction.Details)) RefreshParts();
            else execute(QuickAction.Details);
        }
        else execute(action);
    }

    private void BeginMove(Point screen)
    {
        if (expanded) return;
        if (slide.Enabled) { slide.Stop(); Location = slideTo; }
        down = screen;
        original = Location;
        dragging = false;
    }

    private void MoveTo(Point screen)
    {
        if (down is not Point start) return;
        Size threshold = SystemInformation.DragSize;
        if (!dragging && Math.Abs(screen.X-start.X) < threshold.Width/2 &&
            Math.Abs(screen.Y-start.Y) < threshold.Height/2) return;
        dragging = true;
        var area = layout.Work;
        Location = new Point(
            Math.Clamp(original.X+screen.X-start.X, area.Left, area.Right-Width),
            Math.Clamp(original.Y+screen.Y-start.Y, area.Top, area.Bottom-Height));
    }

    private void EndMove(bool commit)
    {
        if (down == null) return;
        down = null;
        if (!dragging) return;
        dragging = false;
        if (commit)
        {
            Point center = new(Left+Width/2, Top+Height/2);
            var next = layout.Place(preferred, false, center);
            if (!next.Bounds.IsEmpty && next.Dock != preferred) { preferred = next.Dock; remember(preferred); }
        }
        SlideTo(layout.Place(preferred, false).Bounds.Location);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left) BeginMove(PointToScreen(e.Location));
        base.OnMouseDown(e);
    }
    protected override void OnMouseMove(MouseEventArgs e) { MoveTo(PointToScreen(e.Location)); base.OnMouseMove(e); }
    protected override void OnMouseUp(MouseEventArgs e) { EndMove(true); base.OnMouseUp(e); }
    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        if (!Capture) EndMove(false);
        base.OnMouseCaptureChanged(e);
    }

    private sealed class Part : Button
    {
        private readonly QuickSettingsPanel panel;
        internal QuickAction Action { get; }
        internal bool Hovering { get; private set; }
        internal bool Pressed { get; private set; }
        internal bool FocusedByKeyboard => Focused && ShowFocusCues;
        private bool moved;

        internal Part(QuickSettingsPanel owner, QuickAction action, string text)
        {
            panel = owner;
            Action = action;
            AccessibleName = Text = text;
            Cursor = Cursors.Hand;
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            DoubleBuffered = true;
            SetStyle(ControlStyles.Selectable, false);
        }
        protected override void OnMouseEnter(EventArgs e) { Hovering = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { Hovering = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            moved = false;
            if (e.Button == MouseButtons.Left) { Pressed = true; panel.BeginMove(PointToScreen(e.Location)); }
            base.OnMouseDown(e);
        }
        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (Pressed && !panel.expanded)
            {
                panel.MoveTo(PointToScreen(e.Location));
                moved |= panel.dragging;
            }
            base.OnMouseMove(e);
        }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            Pressed = false;
            panel.EndMove(true);
            base.OnMouseUp(e);
        }
        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            if (!Capture && Pressed) { Pressed = false; panel.EndMove(false); }
            base.OnMouseCaptureChanged(e);
        }
        protected override void OnClick(EventArgs e)
        {
            if (moved || panel.dragging) return;
            panel.InvokePart(Action);
            base.OnClick(e);
        }
        protected override void OnPaint(PaintEventArgs e) => panel.DrawPart(e.Graphics, this);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            switchMotion.Dispose();
            slide.Dispose();
            artwork.Dispose();
            phone.Dispose();
            caption.Dispose(); label.Dispose(); heading.Dispose(); number.Dispose(); symbols.Dispose();
        }
        base.Dispose(disposing);
    }
}
