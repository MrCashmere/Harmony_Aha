using System.ComponentModel;
using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using HwCommShare.Independent;

namespace CommShare.Desktop;

internal sealed class SharingWindow : Form
{
    private const int PopupWidth = 256;
    private const string BluetoothBusy = "蓝牙通道被占用，请重开手机蓝牙";
    private PopupTheme theme = PopupTheme.Current;
    private readonly TableLayoutPanel connection = Stack(0);
    private readonly DeviceAvatar phoneIcon = new(phone: true, logicalSize: 32);
    private readonly DeviceAvatar computerIcon = new(phone: false, logicalSize: 17);
    private readonly Label computerName = TextLabel("我的电脑", 8.25f);
    private readonly ToolTip computerInfo = new();
    private readonly Panel pinField = new() { TabStop = false };
    private bool confirmingChange;
    private readonly Label phone = TextLabel("", 9f, true);
    private string? namedAddress;
    private string? phoneName;
    private readonly ConnectionStatus state = new();
    private readonly RadioBadge radioBadge = new();
    private readonly Label detail = TextLabel("", 8.5f);
    private const string DriverHint = "请先安装 Npcap 网络驱动，再开始共享。";
    private readonly Label driverHint = TextLabel(DriverHint, 8.25f);
    private readonly CapsuleButton installDriver = new("安装 Npcap", ButtonTone.Primary);
    private readonly CancellationTokenSource lifetime = new();
    private bool installingDriver;
    private readonly SurfaceCard routes = new();
    private readonly MobileTraffic traffic = new();
    private readonly NetworkNoticeTracker notifications = new();
    private Traffic activity;
    private readonly ActionChip renew = new("重新配对");
    private readonly DevicePicker devices = new();
    private readonly TextBox pin = new() { MaxLength = 6, UseSystemPasswordChar = true, AccessibleName = "六位配对码" };
    private readonly CapsuleButton share = new("配对", ButtonTone.Primary);
    private readonly CapsuleButton secondary = new("更换手机", ButtonTone.Secondary);
    private readonly IPhoneDiscovery discovery;
    private readonly Func<CancellationToken, Task<WifiReadiness>> ensureWifi;
    private CancellationTokenSource? preparingSearch;
    private bool wifiBlocked, checkingWifi;
    private readonly TableLayoutPanel page = Stack(0);
    private readonly TableLayoutPanel actions = Stack(0);
    private readonly Panel viewport = new() { Dock = DockStyle.Fill };
    private readonly PopupResizeSurface resize = new();
    private Rectangle workArea, iconBounds;
    private bool alignTop, fitPending = true;
    private bool animate;
    private int signalStep;
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 500 };
    private readonly System.Windows.Forms.Timer motionTimer = new() { Interval = 15 };
    private readonly Stopwatch entrance = new();
    private Rectangle targetBounds;
    internal long LastShownTick { get; private set; }
    private Process? pairing;
    private readonly SharingGrant grant = new();
    private PhoneSignal? signals;
    private DateTimeOffset requestedAt;
    private Guid? session;
    private PairingAttempt? attempt;
    private bool needsPairing;
    private bool cancelledPairing;
    private bool resumeAfterPairing;
    private bool failedSession;
    private bool pinSubmitted;
    private bool stopping;
    private bool reconnecting;
    private bool sessionRequiresAccountProof;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool CheckNetworkBeforeRetry { get; set; }
    private bool quitWhenStopped;
    private bool sessionReadySignaled;
    private bool lastWifiConnected;
    private bool pendingTilePhoneRoute;
    private NearbyDevice? backgroundAccountCandidate;
    private FileSystemWatcher? sessionWatcher;
    private int watcherRefreshQueued;
    private int idleTrimScheduled;
    private (SignalFrame Frame, string Label)? trayStatus;
    private string? notice;

    internal event Action<SignalFrame, string>? TrayStatusChanged;
    internal event Action? ReadyToExit;
    internal event Action<string?, bool, bool>? SessionEnded;
    internal event Action? SessionReady;
    internal event Action<NetworkNotice>? NetworkChanged;
    internal event Action? ManualStopRequested;
    internal event Action? ManualStartRequested;
    internal event Action? PairingCompleted;
    internal event Action<bool>? LidChanged;
    internal bool OwnsDialog { get; private set; }
    internal bool ChoosingPhone => devices.DroppedDown;

    internal SharingWindow(Func<CancellationToken, Task<WifiReadiness>> ensureWifi, IPhoneDiscovery? discovery = null)
    {
        this.ensureWifi = ensureWifi;
        this.discovery = discovery ?? new PhoneDiscovery();
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        FormBorderStyle = FormBorderStyle.None;
        ControlBox = false;
        Text = "";
        TopMost = true;
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(PopupWidth, 224);
        DoubleBuffered = true;
        Font = new Font("Microsoft YaHei UI", 9);
        MaximizeBox = false;

        page.Dock = DockStyle.Top;
        page.Layout += (_, _) => fitPending = true;
        viewport.Controls.Add(page);
        Controls.Add(viewport);
        Controls.Add(resize);
        page.Padding = new Padding(LogicalToDeviceUnits(12));
        var header = Row(SizeType.Percent, 100, SizeType.AutoSize, 0);
        var title = TextLabel("通信共享", 11.25f, true);
        title.Anchor = AnchorStyles.Left;
        var computer = WindowsDeviceInfo.Read();
        string model = computer.MarketingName ?? $"{computer.Manufacturer} {computer.Model}";
        string description = $"{DisplayName(computer.Name)}\n{DisplayName(model)}".Trim();
        computerName.AccessibleDescription = description;
        computerInfo.SetToolTip(computerName, description);
        computerInfo.SetToolTip(computerIcon, description);
        computerName.Anchor = AnchorStyles.Left;
        var device = Row(SizeType.Absolute, LogicalToDeviceUnits(21), SizeType.AutoSize, 0);
        device.Anchor = AnchorStyles.Right;
        device.Controls.Add(computerIcon, 0, 0);
        device.Controls.Add(computerName, 1, 0);
        header.Controls.Add(title, 0, 0);
        header.Controls.Add(device, 1, 0);
        Add(page, header, bottom: 8);
        Add(page, driverHint, bottom: 6);
        Add(page, installDriver, bottom: 8);
        installDriver.Height = LogicalToDeviceUnits(32);
        installDriver.Click += async (_, _) => await InstallDriverAsync();

        var identity = Row(SizeType.Absolute, LogicalToDeviceUnits(36), SizeType.Percent, 100);
        identity.Controls.Add(phoneIcon, 0, 0);
        var identityText = Stack(0);
        identityText.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        phone.AutoSize = false;
        phone.MinimumSize = new Size(0, LogicalToDeviceUnits(17));
        phone.Height = phone.MinimumSize.Height;
        phone.TextAlign = ContentAlignment.MiddleLeft;
        phone.AutoEllipsis = true;
        Add(identityText, phone, bottom: 1);
        Add(identityText, state);
        var info = Row(SizeType.Percent, 100, SizeType.AutoSize, 0);
        info.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        info.Controls.Add(identityText, 0, 0);
        info.ColumnCount = 3;
        info.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        info.Controls.Add(radioBadge, 1, 0);
        info.Controls.Add(renew, 2, 0);
        renew.Anchor = AnchorStyles.Right;
        identity.Controls.Add(info, 1, 0);
        Add(connection, identity, bottom: 8);
        // Inset the opaque rows past the card corners. The first row includes a secondary line.
        routes.Padding = new Padding(LogicalToDeviceUnits(6), LogicalToDeviceUnits(4), LogicalToDeviceUnits(6), LogicalToDeviceUnits(4));
        Add(routes, new RouteOption("auto", "自动切换", SelectOption));
        Add(routes, new RouteOption("wifi", "Wi-Fi", SelectOption));
        Add(routes, new RouteOption("phone", "移动数据", SelectOption));
        Add(connection, routes, bottom: 8);
        Add(connection, detail, bottom: 8);
        pin.TextAlign = HorizontalAlignment.Center;
        pin.Font = new Font("Segoe UI", 11, FontStyle.Bold);
        pin.BorderStyle = BorderStyle.None;
        pinField.Height = LogicalToDeviceUnits(32);
        pinField.Padding = new Padding(LogicalToDeviceUnits(10), (pinField.Height - pin.PreferredHeight) / 2, LogicalToDeviceUnits(10), 0);
        pin.Dock = DockStyle.Top;
        pinField.Controls.Add(pin);
        PopupControls.RoundSurface(pinField, 10, () => theme.Border);
        Add(connection, devices, bottom: 8);
        Add(connection, pinField, bottom: 8);
        actions.ColumnCount = 2;
        actions.MinimumSize = new Size(0, LogicalToDeviceUnits(32));
        actions.RowCount = 1;
        actions.RowStyles.Add(new RowStyle(SizeType.Absolute, LogicalToDeviceUnits(32)));
        actions.ColumnStyles.Clear();
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        secondary.Margin = new Padding(LogicalToDeviceUnits(8), 0, 0, 0);
        actions.Controls.Add(share, 0, 0);
        actions.Controls.Add(secondary, 1, 0);
        Add(connection, actions);
        Add(page, connection);
        renew.Click += (_, _) => Run(() =>
        {
            notice = null;
            StartPairing(reuseTarget: true);
            RefreshState();
        });
        motionTimer.Tick += (_, _) => StepWindowMotion();
        AcceptButton = share;
        share.Click += async (_, _) =>
        {
            pendingTilePhoneRoute = false;
            if (!confirmingChange && session is null && pairing is null && HasPairing() && !needsPairing)
            {
                await ConnectSavedPhoneAsync();
                return;
            }
            Run(PrimaryAction);
        };
        secondary.Click += (_, _) => Run(SecondaryAction);
        devices.SelectionChanged += () =>
        {
            if (devices.Visible) share.Enabled = devices.SelectedItem is NearbyDevice;
        };
        VisibleChanged += (_, _) =>
        {
            if (!Visible)
            {
                motionTimer.Stop();
                entrance.Reset();
                resize.Finish(clear: true);
                targetBounds = Rectangle.Empty;
                confirmingChange = false;
                StopDiscovery();
                ScheduleMemoryTrim();
            }
            else if (!HasTarget() && pairing is null && session is null) StartDiscovery();
            if (Visible)
            {
                fitPending = true;
                Run(RefreshState);
            }
            else SyncTimer(showRoutes: false);
        };
        timer.Tick += (_, _) =>
        {
            if (trayStatus?.Frame.Connecting == true) signalStep++;
            if (Visible || session.HasValue || pairing is not null || quitWhenStopped) Run(RefreshState);
            else SyncTimer(showRoutes: false);
        };
        FormClosing += (_, args) =>
        {
            if (args.CloseReason != CloseReason.UserClosing) return;
            args.Cancel = true;
            Hide();
        };
        ApplyTheme(theme);
    }

    private static readonly Guid LidSwitch = new("BA3E0F4D-B817-4094-A2D1-D56379E6A0F3");
    private nint lidNotification;

    [DllImport("user32.dll")]
    private static extern nint RegisterPowerSettingNotification(nint window, in Guid setting, uint flags);

    [DllImport("user32.dll")]
    private static extern bool UnregisterPowerSettingNotification(nint notification);

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        PopupControls.ApplyWindowFrame(this, theme);
        lidNotification = RegisterPowerSettingNotification(Handle, in LidSwitch, 0);
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        if (lidNotification != 0) UnregisterPowerSettingNotification(lidNotification);
        lidNotification = 0;
        base.OnHandleDestroyed(e);
    }

    protected override void WndProc(ref Message m)
    {
        const int WmPowerBroadcast = 0x218, PowerSettingChange = 0x8013;
        if (m.Msg == WmPowerBroadcast && m.WParam == PowerSettingChange && m.LParam != 0 &&
            Marshal.PtrToStructure<Guid>(m.LParam) == LidSwitch && Marshal.ReadInt32(m.LParam, 16) == sizeof(int))
        {
            int state = Marshal.ReadInt32(m.LParam, 20);
            if (state is 0 or 1) LidChanged?.Invoke(state == 1);
        }
        base.WndProc(ref m);
    }

    internal void ApplyTheme(PopupTheme colors)
    {
        if (theme != colors) resize.Finish(clear: true);
        theme = colors;
        SuspendLayout();
        BackColor = theme.Canvas;
        ForeColor = theme.Text;
        connection.BackColor = theme.Canvas;
        detail.ForeColor = computerName.ForeColor = driverHint.ForeColor = theme.Muted;
        phoneIcon.Theme = computerIcon.Theme = theme;
        radioBadge.ForeColor = theme.Muted;
        renew.Theme = theme;
        devices.Theme = theme;
        pinField.BackColor = pin.BackColor = theme.Secondary;
        pin.ForeColor = theme.Text;
        share.Theme = secondary.Theme = installDriver.Theme = theme;
        routes.Theme = theme;
        ResumeLayout(true);
        PopupControls.ApplyWindowFrame(this, theme);
        Run(RefreshState);
        Invalidate(true);
    }

    private static string DisplayName(string text) =>
        string.Join(' ', text.Replace('\u00B7', ' ').Split(' ', StringSplitOptions.RemoveEmptyEntries));

    internal bool CanUseSavedPhone => !IsDisposed && !quitWhenStopped && !needsPairing &&
        !confirmingChange && !checkingWifi && pairing is null && HasPairing();

    internal bool IsSessionActive => session.HasValue;
    internal bool IsGrantReady => grant.Ready;
    internal bool NeedsUnboundDiscovery => !IsDisposed && !quitWhenStopped && !HasPairing() &&
        pairing is null && !session.HasValue;

    internal byte QuickTileState => stopping || grant.Preparing ? (byte)0x50 :
        needsPairing || pairing is not null ? (byte)0x60 : failedSession ? (byte)0x70 :
        trayStatus?.Frame.TileState ?? 0;

    internal byte QuickTileWithTraffic => MobileTraffic.Encode(QuickTileState, activity);

    internal void StopFromTile()
    {
        if (session.HasValue && !stopping)
        {
            ManualStopRequested?.Invoke();
            Run(() => { RequestStop(); RefreshState(); });
        }
    }

    internal async Task ActivateFromTileAsync()
    {
        if (IsDisposed || OwnsDialog) return;
        if (session.HasValue && !stopping)
        {
            Run(() => SelectRoute("phone"));
            return;
        }
        if (!CanUseSavedPhone || grant.Preparing) return;
        pendingTilePhoneRoute = true;
        await ConnectSavedPhoneAsync();
    }

    internal void DeactivateFromTile()
    {
        if (!session.HasValue || stopping) return;
        if (sessionReadySignaled && lastWifiConnected)
        {
            Run(() => SelectRoute("auto"));
            return;
        }
        StopFromTile();
    }

    internal void StartAutoSharing(bool requireAccountProof)
    {
        if (!CanUseSavedPhone || session.HasValue || !grant.Ready) return;
        pendingTilePhoneRoute = false;
        Run(() =>
        {
            notice = null;
            StartSharing(requireAccountProof ? SharingTrigger.Automatic : SharingTrigger.Offline, requireAccountProof);
            RefreshState();
        });
    }

    internal void SetBackgroundAccountCandidate(NearbyDevice? candidate)
    {
        backgroundAccountCandidate = candidate;
        discovery.SeedAccountCandidate(candidate);
        if (!IsDisposed && !session.HasValue && pairing is null && !HasTarget())
            Run(RefreshState);
    }

    internal async Task ConnectSavedPhoneAsync(bool atLogin = false)
    {
        if (!CanUseSavedPhone || session.HasValue || grant.Preparing) return;
        if (!grant.Ready) await PrepareSharingAsync();
        if (!CanUseSavedPhone || session.HasValue || !grant.Ready) return;
        checkingWifi = true;
        WifiReadiness wifi;
        try { wifi = await ensureWifi(lifetime.Token); }
        catch (OperationCanceledException) { return; }
        finally { checkingWifi = false; }
        if (!CanUseSavedPhone || session.HasValue || !grant.Ready) return;
        if (wifi == WifiReadiness.Blocked)
        {
            notice = "请开启电脑 Wi-Fi";
            pendingTilePhoneRoute = false;
            Run(RefreshState);
            return;
        }
        if (atLogin) Run(() => { StartSharing(SharingTrigger.Automatic); RefreshState(); });
        else Run(PrimaryAction);
    }

    private void StopDiscovery()
    {
        preparingSearch?.Cancel();
        preparingSearch = null;
        discovery.Stop();
    }

    private async void StartDiscovery()
    {
        StopDiscovery();
        wifiBlocked = false;
        using var search = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        preparingSearch = search;
        try
        {
            var wifi = await ensureWifi(search.Token);
            if (search.IsCancellationRequested || !Visible || HasTarget() || pairing != null || session != null) return;
            wifiBlocked = wifi == WifiReadiness.Blocked;
            discovery.Start();
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (preparingSearch == search)
            {
                preparingSearch = null;
                if (!IsDisposed && Visible) Run(RefreshState);
            }
        }
    }

    internal async Task PrepareSharingAsync()
    {
        if (IsDisposed || grant.Preparing || grant.Ready || installingDriver || !NpcapSetup.Installed) return;
        OwnsDialog = true;
        notice = null;
        share.Enabled = false;
        try { await grant.PrepareAsync(); }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { notice = "已取消授权"; }
        catch (InvalidDataException ex) { notice = ex.Message; }
        catch (Exception ex) when (ex is IOException or Win32Exception or OperationCanceledException or UnauthorizedAccessException or ObjectDisposedException)
        { notice = "请使用当前账户授权"; }
        finally { OwnsDialog = false; }
        if (!IsDisposed) Run(RefreshState);
    }

    private async Task InstallDriverAsync()
    {
        if (installingDriver || NpcapSetup.Installed) return;
        OwnsDialog = installingDriver = true;
        installDriver.Enabled = false;
        driverHint.Text = DriverHint;
        try
        {
            await NpcapSetup.InstallAsync(this, text => driverHint.Text = text, lifetime.Token);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { driverHint.Text = DriverText.Current.Cancelled; }
        catch (OperationCanceledException) { if (!IsDisposed) driverHint.Text = DriverText.Current.Timeout; }
        catch (InvalidDataException) { driverHint.Text = DriverText.Current.Invalid; }
        catch (Exception ex) when (ex is HttpRequestException or IOException or Win32Exception or UnauthorizedAccessException)
        { driverHint.Text = DriverText.Current.Failed; }
        finally
        {
            OwnsDialog = installingDriver = false;
            if (!IsDisposed)
            {
                installDriver.Enabled = true;
                Run(RefreshState);
                if (Visible) Activate();
            }
        }
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData != Keys.Escape) return base.ProcessCmdKey(ref msg, keyData);
        if (confirmingChange) { confirmingChange = false; Run(RefreshState); return true; }
        Hide();
        return true;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !IsDisposed)
        {
            lifetime.Cancel();
            computerInfo.Dispose();
            lifetime.Dispose();
            sessionWatcher?.Dispose();
            sessionWatcher = null;
            timer.Dispose();
            motionTimer.Dispose();
            discovery.Dispose();
            signals?.Dispose();
            grant.Dispose();
        }
        base.Dispose(disposing);
    }

    internal void FitTo(Rectangle area, Rectangle? icon = null)
    {
        workArea = area;
        iconBounds = icon ?? new Rectangle(area.Left + area.Width / 2, area.Bottom, 1, 1);
        alignTop = iconBounds.Top + iconBounds.Height / 2 < area.Top + area.Height / 2;
        fitPending = true;
        if (Visible) FitContent();
        else Bounds = Placement(Size);
    }

    private Rectangle Placement(Size size)
    {
        int gap = LogicalToDeviceUnits(8);
        int center = iconBounds.Left + iconBounds.Width / 2;
        int x = Math.Clamp(center - size.Width / 2, workArea.Left + gap,
            Math.Max(workArea.Left + gap, workArea.Right - size.Width - gap));
        int y = alignTop ? iconBounds.Bottom + gap : iconBounds.Top - size.Height - gap;
        y = Math.Clamp(y, workArea.Top + gap, Math.Max(workArea.Top + gap, workArea.Bottom - size.Height - gap));
        return new Rectangle(new Point(x, y), size);
    }

    internal void ShowAnimated()
    {
        LastShownTick = Environment.TickCount64;
        if (!Visible)
        {
            // Hidden WinForms children report Visible=false. Measure on the first
            // visible layout, before revealing any pixels or starting the clock.
            bool animateIn = UiMotion.Enabled;
            Opacity = animateIn ? 0 : 1;
            Show();
            fitPending = true;
            FitContent();
            if (animateIn && !targetBounds.IsEmpty)
            {
                entrance.Restart();
                StepWindowMotion();
                motionTimer.Start();
            }
            else Opacity = 1;
        }
        SetForegroundWindow(Handle);
        Activate();
    }

    private void FitContent()
    {
        if (!fitPending || workArea.IsEmpty || !Visible) return;
        int margin = LogicalToDeviceUnits(16);
        int width = Math.Min(LogicalToDeviceUnits(PopupWidth), workArea.Width - margin);
        int maxHeight = workArea.Height - margin;
        if (width <= 0 || maxHeight <= 0) return;
        WrapText(page, width - page.Padding.Horizontal);
        int desired = page.GetPreferredSize(new Size(width, 0)).Height;
        // Only a genuinely short display needs scrolling. Never lay out a full
        // page against an intermediate animated height.
        bool overflow = desired > maxHeight;
        if (overflow)
            WrapText(page, width - page.Padding.Horizontal - SystemInformation.VerticalScrollBarWidth);
        if (viewport.AutoScroll && !overflow) viewport.AutoScroll = false;
        var next = Placement(new Size(width, Math.Min(desired, maxHeight)));
        bool heightChange = targetBounds.Width == width && targetBounds.Height != next.Height;
        bool canAnimate = !overflow && UiMotion.Enabled;
        targetBounds = next;
        if (heightChange && canAnimate && page.Size == next.Size && Opacity == 1 &&
            resize.Begin(page, actions.Height + page.Padding.Bottom + LogicalToDeviceUnits(5)))
        {
            entrance.Restart();
            motionTimer.Start();
        }
        else if (entrance.IsRunning && canAnimate) StepWindowMotion();
        else
        {
            motionTimer.Stop();
            entrance.Reset();
            if (!canAnimate) resize.Finish(clear: true);
            if (Bounds != next) Bounds = next;
            if (canAnimate && !session.HasValue && page.Size == next.Size)
                resize.Remember(page);
        }
        if (!viewport.AutoScroll && overflow) viewport.AutoScroll = true;
        fitPending = false;
    }

    private void StepWindowMotion()
    {
        if (!Visible || IsDisposed) { motionTimer.Stop(); return; }
        if (resize.Running)
        {
            float elapsed = Math.Min(1, (float)entrance.Elapsed.TotalMilliseconds / 220f);
            float progress = elapsed * elapsed * (3 - 2 * elapsed);
            int height = resize.StartHeight + (int)MathF.Round((targetBounds.Height - resize.StartHeight) * progress);
            var bounds = Placement(new Size(targetBounds.Width, height));
            if (Bounds != bounds) Bounds = bounds;
            resize.Advance(progress);
            if (elapsed >= 1)
            {
                motionTimer.Stop();
                entrance.Reset();
                resize.Finish();
                viewport.Refresh();
            }
            return;
        }
        float t = (float)entrance.Elapsed.TotalMilliseconds / 180f;
        float eased = UiMotion.EaseOutCubic(t);
        int offset = (int)MathF.Round(LogicalToDeviceUnits(8) * (1 - eased));
        var position = targetBounds;
        position.Offset(0, alignTop ? -offset : offset);
        if (Bounds != position) Bounds = position;
        Opacity = eased;
        if (t >= 1)
        {
            motionTimer.Stop();
            entrance.Reset();
        }
    }

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hWnd);

    private void PrimaryAction()
    {
        notice = null;
        if (confirmingChange) { confirmingChange = false; ForgetPhone(); return; }
        if (session.HasValue) { ManualStopRequested?.Invoke(); RequestStop(); }
        else if (pairing is not null) SubmitPin();
        else if (needsPairing) StartPairing(reuseTarget: true);
        else if (HasPairing()) { ManualStartRequested?.Invoke(); StartSharing(); }
        else StartPairing();
        RefreshState();
    }

    private void StartPairing(bool reuseTarget = false)
    {
        if (pairing is not null || session.HasValue || quitWhenStopped) return;
        if (!reuseTarget)
        {
            if (devices.SelectedItem is not NearbyDevice target) return;
            if (!discovery.Snapshot().Devices.Any(item => item.Address == target.Address))
            {
                RefreshState();
                return;
            }
            Directory.CreateDirectory(ProductStorage.Pairing);
            File.WriteAllText(ProductStorage.TargetFile, target.Address);
            try { File.WriteAllText(ProductStorage.TargetNameFile, DisplayName(target.Name)); } catch { }
        }
        if (!HasTarget()) return;
        StopDiscovery();
        cancelledPairing = false;
        resumeAfterPairing = needsPairing && failedSession && grant.Ready;
        pinSubmitted = false;
        pin.Clear();
        attempt = new PairingAttempt(ProductStorage.Pairing);
        try
        {
            pairing = StartProcess("HwCommShare.Independent.exe", "pair", "--state", attempt.DirectoryPath,
                "--target-file", ProductStorage.TargetFile, "--pin-file", attempt.PinPath, "--output", attempt.Report);
        }
        catch { attempt.Dispose(); attempt = null; throw; }
    }

    private void SubmitPin()
    {
        string value = pin.Text;
        if (value.Length != 6 || !value.All(char.IsAsciiDigit))
        {
            notice = "配对码须为六位数字";
            return;
        }
        string pinPath = attempt!.PinPath;
        string temporary = pinPath + ".tmp";
        try
        {
            File.WriteAllText(temporary, value);
            File.Move(temporary, pinPath!);
            pinSubmitted = true;
        }
        finally
        {
            pin.Clear();
            File.Delete(temporary);
        }
    }

    private void StartSharing(SharingTrigger trigger = SharingTrigger.Manual, bool requireAccountProof = false)
    {
        EnsureSessionWatcher();
        Guid id = Guid.NewGuid();
        grant.Start(id, requireAccountProof);
        sessionRequiresAccountProof = requireAccountProof;
        if (pendingTilePhoneRoute)
        {
            pendingTilePhoneRoute = false;
            grant.SetRoutePreference("phone");
        }
        requestedAt = DateTimeOffset.UtcNow;
        notifications.Begin(trigger);
        traffic.Reset();
        session = id;
        sessionReadySignaled = false;
        signalStep = 0;
        animate = UiMotion.Enabled;
        failedSession = false;
        stopping = false;
        reconnecting = trigger == SharingTrigger.Retry;
    }

    private void EnsureSessionWatcher()
    {
        if (sessionWatcher is not null) return;
        string dir = ProductStorage.PreparedSession;
        if (!Directory.Exists(dir)) return;
        try
        {
            var watcher = new FileSystemWatcher(dir, "*.json")
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite,
                EnableRaisingEvents = true
            };
            void Queue(object _, FileSystemEventArgs __)
            {
                if (IsDisposed || !IsHandleCreated) return;
                if (Interlocked.Exchange(ref watcherRefreshQueued, 1) != 0) return;
                try
                {
                    BeginInvoke(() =>
                    {
                        Interlocked.Exchange(ref watcherRefreshQueued, 0);
                        if (!IsDisposed && (Visible || session.HasValue || quitWhenStopped)) Run(RefreshState);
                    });
                }
                catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
                {
                    Interlocked.Exchange(ref watcherRefreshQueued, 0);
                }
            }
            watcher.Changed += Queue;
            watcher.Created += Queue;
            watcher.Renamed += Queue;
            sessionWatcher = watcher;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
    }

    private static Process StartProcess(string program, params string[] arguments)
    {
        string path = Path.Combine(AppContext.BaseDirectory, program);
        var start = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Hidden,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(path)!
        };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        return Process.Start(start) ?? throw new IOException("Windows 未能启动通信共享进程。");
    }

    private void RequestStop()
    {
        if (session is not Guid id || stopping) return;
        grant.Stop();
        stopping = true;
    }

    private void SelectOption(string target) => Run(() => SelectRoute(target));

    private void SelectRoute(string target)
    {
        if (!session.HasValue || stopping || !grant.Ready) return;
        if (target == "wifi" && !lastWifiConnected)
        {
            notice = "请先连接 Wi-Fi";
            grant.SetRoutePreference("auto");
            RefreshState();
            return;
        }
        notice = null;
        grant.SetRoutePreference(target);
        RefreshState();
    }

    private void SecondaryAction()
    {
        if (pairing is not null)
        {
            cancelledPairing = true;
            if (!pairing.HasExited) pairing.Kill();
            notice = "已取消配对";
            return;
        }
        if (session.HasValue) return;
        if (!HasTarget())
        {
            notice = null;
            StartDiscovery();
            RefreshState();
            return;
        }
        confirmingChange = !confirmingChange;
        RefreshState();
        if (confirmingChange) secondary.Focus();
    }

    private void ForgetPhone()
    {
        foreach (string name in new[] { "binding.dpapi", "pending-binding-seed.dpapi", "phone.txt", "phone-name.txt",
            SameAccountTrustStore.ExpectedFileName, SameAccountTrustStore.VerifiedPeerFileName, RfcommChannelCache.FileName })
            File.Delete(Path.Combine(ProductStorage.Pairing, name));
        needsPairing = failedSession = false;
        notice = null;
        StartDiscovery();
        RefreshState();
    }

    private void RefreshState()
    {
        page.SuspendLayout();
        connection.SuspendLayout();
        try { UpdateControls(); }
        finally
        {
            connection.ResumeLayout(true);
            page.ResumeLayout(true);
        }
        FitContent();
        if (quitWhenStopped && session is null && pairing is null) ReadyToExit?.Invoke();
    }

    private void UpdateControls()
    {
        ObserveSession();
        ObservePairing();
        bool known = HasTarget();
        bool paired = known && HasPairing();
        bool driverNeeded = !session.HasValue && !grant.Ready && (installingDriver || !NpcapSetup.Installed);
        driverHint.Visible = installDriver.Visible = driverNeeded;
        installDriver.Text = installingDriver ? "正在安装…" : "安装 Npcap";
        needsPairing = known && (!paired || needsPairing);
        if (known && Visible && namedAddress is null)
        {
            namedAddress = File.ReadAllText(ProductStorage.TargetFile).Trim();
            if (File.Exists(ProductStorage.TargetNameFile))
                phoneName = DisplayName(File.ReadAllText(ProductStorage.TargetNameFile).Trim());
            _ = ReadPhoneNameAsync(namedAddress);
        }
        if (!known) { namedAddress = null; phoneName = null; }
        phone.Text = !string.IsNullOrWhiteSpace(phoneName) ? DisplayName(phoneName) : known ? "华为手机" : "附近的手机";
        string? outcome = pairing is null ? null : Value(ProductStorage.ReadJson(attempt!.Report + ".progress.json"), "outcome");
        bool waitingForPin = outcome == "WaitingForPin" && !pinSubmitted;
        bool selecting = !known && pairing is null && session is null;
        var nearby = selecting && Visible && preparingSearch == null
            ? discovery.Snapshot()
            : (Devices: Array.Empty<NearbyDevice>(), Searching: preparingSearch != null, Failed: false);
        devices.Visible = selecting;
        if (selecting && Visible)
            devices.SetOptions(nearby.Devices, nearby.Devices.Length != 0 ? "请选择手机" :
                nearby.Failed ? "请开启电脑蓝牙" : "请打开手机蓝牙设置");
        bool focusPin = waitingForPin && !pin.Visible && Visible;
        pinField.Visible = waitingForPin;
        if (focusPin) pin.Focus();
        renew.Visible = !confirmingChange && paired && !needsPairing && session is null && pairing is null && !grant.Preparing && !checkingWifi;
        secondary.Visible = session is null;
        secondary.Enabled = !grant.Preparing && !checkingWifi || pairing is not null;
        secondary.Text = confirmingChange ? "取消" : pairing is not null ? "取消配对" : known ? "更换手机" : "重新搜索";
        share.Enabled = session is not null ? !stopping : pairing is not null ? waitingForPin :
            needsPairing || (!grant.Preparing && !checkingWifi && (paired ? !driverNeeded : devices.SelectedItem is NearbyDevice));
        if (!session.HasValue && !confirmingChange)
            share.Text = pairing is not null ? "确认配对" : needsPairing ? "重新配对" :
                !paired ? "配对" : grant.Preparing ? "正在准备…" : failedSession ? "重新连接" : "开始共享";
        bool showRoutes = false;
        SignalReading badge = default;
        activity = Traffic.None;
        string routePreference = "auto";
        string? wifiHint = null;
        bool mobile = false;
        Color statusColor = theme.Muted;
        share.Tone = confirmingChange ? ButtonTone.Danger : session.HasValue ? ButtonTone.StopAction :
            driverNeeded && !share.Enabled ? ButtonTone.Secondary : ButtonTone.Primary;
        secondary.Tone = ButtonTone.Secondary;
        AcceptButton = confirmingChange ? secondary : share;
        if (session is Guid id)
        {
            var status = ProductStorage.ReadJson(Path.Combine(ProductStorage.PreparedSession, $"{id:N}.status.json"));
            string? phase = Value(status, "phase");
            bool ready = phase == "ready" && status!.Value.TryGetProperty("timeUtc", out var time) &&
                time.TryGetDateTimeOffset(out var updated) && DateTimeOffset.UtcNow - updated < TimeSpan.FromSeconds(15);
            bool cleaning = stopping || phase is "stopped" or "failed";
            if (ready && !cleaning && signals is null && File.Exists(ProductStorage.TargetFile) &&
                ulong.TryParse(File.ReadAllText(ProductStorage.TargetFile).Trim().Replace(":", ""), System.Globalization.NumberStyles.HexNumber,
                    System.Globalization.CultureInfo.InvariantCulture, out var address))
                signals = new PhoneSignal(address, () =>
                {
                    if (!IsDisposed && IsHandleCreated)
                    {
                        try { BeginInvoke(() => { if (!IsDisposed && session.HasValue) Run(RefreshState); }); }
                        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException) { }
                    }
                });
            int? wifi = ready && status!.Value.TryGetProperty("wifiDirectRssi", out var sample) &&
                sample.ValueKind == JsonValueKind.Number && sample.TryGetInt32(out int dbm) ? dbm : null;
            SignalReading signal = ready && !cleaning ? signals?.Snapshot(wifi) ?? new(null, wifi) : default;

            string? activeNetwork = Value(status, "activeNetwork");
            routePreference = Value(status, "routePreference") ?? "auto";
            lastWifiConnected = status is { ValueKind: JsonValueKind.Object } stObj &&
                stObj.TryGetProperty("wifiConnected", out var wc) && wc.ValueKind == JsonValueKind.True;
            showRoutes = ready && !cleaning;
            string readyText = activeNetwork switch
            {
                "phone" => "使用移动数据",
                "wifi" => "使用 Wi-Fi",
                "other" => "使用其他网络",
                "mixed" => "多网络分流",
                _ => "正在检查网络"
            };
            var frame = SignalFrame.ForSession(ready, cleaning, activeNetwork, signal, signalStep, animate);
            mobile = frame.ShowOnTaskbar;
            if (showRoutes)
            {
                badge = signal;
                var notification = notifications.Ready(activeNetwork, routePreference, Value(status, "selectionReason"));
                if (notification != NetworkNotice.None) NetworkChanged?.Invoke(notification);
                if (!sessionReadySignaled)
                {
                    sessionReadySignaled = true;
                    SessionReady?.Invoke();
                }
            }
            activity = traffic.Observe(frame.ShowOnTaskbar ? status : null, DateTimeOffset.UtcNow);
            share.Text = cleaning || ready ? "停止共享" : "取消连接";
            share.Enabled = !cleaning;
            string computerRoute = activeNetwork == "mixed" ? "电脑使用多个网络" : "电脑" + readyText;
            state.Text = cleaning ? "正在停止" : ready ? computerRoute :
                Value(ProductStorage.ReadJson(Path.Combine(ProductStorage.PreparedSession, $"{id:N}.progress.json")), "stage") switch
                {
                    "direct-wait" => "正在等待 Wi-Fi 直连释放",
                    "bluetooth" => "正在连接蓝牙",
                    "bluetooth-retry" => "正在重试蓝牙连接",
                    "authentication" => "正在验证身份",
                    "interface-exchange" or "phone-join" => "正在建立 Wi-Fi 直连",
                    "data-channel" or "verify-link" => "正在验证直连",
                    "direct-verified" => "正在等待手机就绪",
                    "mobile-request" => "正在请求移动数据",
                    "phone-route" or "verify-dns" or "verify-tcp" => "正在检查网络",
                    "adapter" => "正在配置网络",
                    _ => reconnecting ? "正在重新连接" : "正在连接"
                };
            wifiHint = showRoutes ? Value(status, "selectionReason") switch
            {
                "wifi-recovering" => "正在恢复",
                "checking-wifi" => "正在检查",
                "wifi-limited" => "连接受限",
                _ => !lastWifiConnected ? "未连接" : null
            } : null;
            detail.Text = notice ?? "";
            string trayText = showRoutes ? readyText : state.Text;
            UpdateTray(frame with { Activity = activity },
                showRoutes && signal.Bars is int bars ? $"{trayText}，信号{bars}格" : trayText);
        }
        else if (pairing is not null)
        {
            state.Text = waitingForPin ? "输入手机上的六位配对码" : pinSubmitted ? "正在验证配对" :
                outcome is "RenewalConfirmationPending" or "PhoneConfirmationPending" ? "请在手机上确认" : "正在连接手机";
            detail.Text = notice ?? "";
            UpdateTray(default, state.Text);
        }
        else if (confirmingChange)
        {
            state.Text = "清除这台电脑上的配对记录？";
            statusColor = theme.Danger;
            detail.Text = "";
            share.Text = "清除配对";
            share.Enabled = true;
        }
        else
        {
            state.Text = checkingWifi ? "正在检查 Wi-Fi" : needsPairing ? paired ? "需要重新验证" : "配对未完成" :
                failedSession ? "未连接" :
                paired ? grant.Preparing ? "正在准备" : driverNeeded ? "等待安装 Npcap" : "已配对" :
                wifiBlocked ? "请开启电脑 Wi-Fi" : nearby.Devices.Length > 0 ? "选择手机" :
                nearby.Searching ? "正在搜索" : "未找到手机";
            detail.Text = notice ?? "";
            if (needsPairing || failedSession) statusColor = theme.Warning;
            else if (paired && grant.Ready) statusColor = theme.Accent;
            string idleTray = needsPairing || failedSession ? state.Text :
                !known && backgroundAccountCandidate is not null ? "已发现同账号手机" : "未连接";
            UpdateTray(default, idleTray);
        }
        // Keep one stable card for the whole paired lifecycle. A disabled row
        // cannot submit a route change before the engine acknowledges readiness.
        bool keepCard = showRoutes || session.HasValue ||
            (paired && !needsPairing && !driverNeeded && pairing is null && !confirmingChange);
        routes.Visible = keepCard;
        if (keepCard)
        {
            foreach (RouteOption option in routes.Controls)
            {
                option.Enabled = showRoutes && (option.Route != "wifi" || lastWifiConnected);
                option.Checked = showRoutes && routePreference == option.Route;
                if (option.Route == "wifi") option.Text = wifiHint is null ? "Wi-Fi" : "Wi-Fi " + wifiHint;
            }
        }
        phoneIcon.SetConnectionState(isConnected: showRoutes, isConnecting: session.HasValue && !showRoutes && !stopping);
        radioBadge.UpdateSignal(badge, mobile, activity);
        SyncTimer(showRoutes);
        state.ForeColor = statusColor;
        detail.Visible = detail.Text.Length > 0;
    }

    private void SyncTimer(bool showRoutes)
    {
        bool active = Visible || session.HasValue || pairing is not null || quitWhenStopped;
        if (!active)
        {
            if (timer.Enabled) timer.Stop();
            return;
        }
        int desired = showRoutes ? (Visible ? 1000 : 2000) : session.HasValue || pairing is not null ? 180 : 500;
        if (timer.Interval != desired) timer.Interval = desired;
        if (!timer.Enabled) timer.Start();
    }

    private void ScheduleMemoryTrim()
    {
        if (Interlocked.Exchange(ref idleTrimScheduled, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(1500);
                if (!IsDisposed) MemoryTrimmer.TrimWorkingSet(compactLoh: true);
            }
            catch { }
            finally { Interlocked.Exchange(ref idleTrimScheduled, 0); }
        });
    }

    private async Task ReadPhoneNameAsync(string target)
    {
        if (!ulong.TryParse(target.Replace(":", ""), System.Globalization.NumberStyles.HexNumber,
            System.Globalization.CultureInfo.InvariantCulture, out var address)) return;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            using var device = await Windows.Devices.Bluetooth.BluetoothDevice.FromBluetoothAddressAsync(address).AsTask(timeout.Token);
            if (device is not null && device.BluetoothAddress == address && namedAddress == target && !IsDisposed)
            {
                phoneName = device.Name;
                if (!string.IsNullOrWhiteSpace(phoneName))
                    try { File.WriteAllText(ProductStorage.TargetNameFile, DisplayName(phoneName)); } catch { }
            }
        }
        catch (Exception error) when (error is OperationCanceledException or System.Runtime.InteropServices.COMException or
            UnauthorizedAccessException or IOException or InvalidOperationException) { }
    }

    private void UpdateTray(SignalFrame frame, string label)
    {
        if (trayStatus == (frame, label)) return;
        trayStatus = (frame, label);
        TrayStatusChanged?.Invoke(frame, label);
    }

    private void ObservePairing()
    {
        if (pairing?.HasExited != true) return;
        pairing.Dispose();
        pairing = null;
        pin.Clear();
        using var finished = attempt!;
        attempt = null;
        if (cancelledPairing || quitWhenStopped) return;
        var report = ProductStorage.ReadJson(finished.Report);
        JsonElement? result = report is { ValueKind: JsonValueKind.Object } root &&
            root.TryGetProperty("pairing", out var data) ? data : null;
        bool saved = pinSubmitted && finished.Publish(result);
        if (report.HasValue)
        {
            try { ProductStorage.WriteJson(Path.Combine(ProductStorage.Pairing, "pairing-result.json"), report.Value); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        if (saved)
        {
            needsPairing = failedSession = false;
            notice = null;
            PairingCompleted?.Invoke();
            if (resumeAfterPairing && grant.Ready)
            {
                notice = null;
                StartSharing(SharingTrigger.Retry);
            }
            return;
        }
        notice = report is { ValueKind: JsonValueKind.Object } failed &&
            failed.TryGetProperty("socketError", out var socket) && socket.ValueKind == JsonValueKind.Number &&
            socket.TryGetInt32(out int code) && code == (int)SocketError.AddressAlreadyInUse
            ? BluetoothBusy : Value(result, "outcome") switch
        {
            "PhoneConfirmationRejectedOrMismatched" => "请解锁手机后重试",
            "ReceiveDeadline" => "配对超时",
            "UnsupportedPinNegotiationResponse" or "UnsupportedAuthenticationVersion" => "手机不支持此配对方式",
            "ProtocolOrCryptographicValidationFailed" or "PhoneAuthenticationError" => "验证失败，请使用新配对码",
            _ => "请检查手机蓝牙"
        };
    }

    private void ObserveSession()
    {
        if (session is not Guid id) return;
        var current = ProductStorage.ReadJson(Path.Combine(ProductStorage.PreparedSession, "current.json"));
        if (Value(current, "id") != id.ToString("N"))
        {
            if (!grant.Ready) FinishSession(null, null, null);
            else if (DateTimeOffset.UtcNow - requestedAt > TimeSpan.FromSeconds(15)) { grant.Stop(); FinishSession(null, null, null); }
            return;
        }
        string? phase = Value(current, "phase");
        if (phase is "failed" or "stopped" || !grant.Ready)
            FinishSession(phase, Value(current, "action"), Value(current, "recovery"));
    }

    private void FinishSession(string? phase, string? action, string? recovery)
    {
        var report = ProductStorage.ReadJson(Path.Combine(ProductStorage.PreparedSession, $"{session:N}.report.json"));
        string? failedAt = Value(report, "failureStage");
        if (failedAt is null && report is { ValueKind: JsonValueKind.Object } json &&
            json.TryGetProperty("error", out var error) && Value(error, "method") == "Connect")
            failedAt = Value(error, "socketError") == nameof(SocketError.AddressAlreadyInUse) ? "bluetooth-busy" : "bluetooth";
        var trust = TrustStatus.Failure(report);
        bool cancelled = stopping || phase == "stopped";
        needsPairing = !cancelled && trust is not null;
        failedSession = !cancelled;
        if (needsPairing) failedAt = trust;
        else if (failedAt is null && action == "sharing" && report is { ValueKind: JsonValueKind.Object } result &&
            result.TryGetProperty("authentication", out var authentication))
            failedAt = Value(authentication, "outcome");
        signals?.Dispose();
        signals = null;
        session = null;
        bool transient = action == "wifi-direct-lost" || (action == "sharing" && failedAt is "mobile-timeout" or "bluetooth-lost");
        if (phase == "failed" && transient && !CheckNetworkBeforeRetry && !needsPairing && !stopping &&
            !reconnecting && !quitWhenStopped && grant.Ready)
        {
            StartSharing(SharingTrigger.Retry, sessionRequiresAccountProof);
            return;
        }
        int? phoneResult = report is JsonElement { ValueKind: JsonValueKind.Object } data &&
            data.TryGetProperty("phoneResult", out var code) && code.ValueKind == JsonValueKind.Number &&
            code.TryGetInt32(out int number) ? number : null;
        stopping = false;
        notice = cancelled ? null : action switch
        {
            "dependencies" => "请检查 Npcap 和应用文件",
            "wifi-off" => "请开启电脑 Wi-Fi",
            "wifi-direct-lost" => "直连中断，请检查电脑 Wi-Fi",
            "startup-timeout" => "连接超时",
            _ => failedAt switch
            {
                "firewall" => "防火墙未允许手机直连",
                "account-mismatch" => "手机未登录同一华为账号",
                "trust" => "手机未接受原配对",
                "identity-mismatch" => "手机身份已变更，请核对设备",
                "local-binding" => "无法读取配对记录",
                "proof-failed" => "身份验证失败，请核对手机",
                "group-unavailable" => "手机未提供当前配对记录",
                "direct-authentication" => "Wi-Fi 直连验证未完成",
                "AuthenticationDeadline" or "PeerClosed" or "BrControlStoppedAuthentication" => "身份验证中断，请重试",
                "UnsupportedPeerValidationRequirement" => "暂不支持此认证方式",
                "direct-busy" => "Wi-Fi 直连被占用，请结束投屏或热点",
                "direct-setup" => "请检查电脑 Wi-Fi 和移动热点",
                "bluetooth-busy" => BluetoothBusy,
                "bluetooth-lost" => "手机蓝牙连接已断开",
                "bluetooth" => "请检查手机蓝牙",
                "interface-timeout" => "手机未响应 Wi-Fi 直连请求",
                "interface-exchange" or "phone-join" => "Wi-Fi 直连失败",
                "direct-rejected" when phoneResult == -426114923 => "请检查手机 WLAN、移动数据和通信共享",
                "mobile-rejected" when phoneResult == 1 => "手机未允许共享移动数据",
                "mobile-rejected" when phoneResult == 2 => "请关闭手机热点",
                "mobile-rejected" when phoneResult == 3 => "其他设备正在使用手机热点",
                "direct-rejected" or "mobile-rejected" => "手机未接受共享请求",
                "mobile-timeout" => "共享超时，请检查手机通信共享",
                "data-channel" => "手机连接已中断",
                _ => "连接失败，请重试"
            }
        };
        if (recovery == "restore-timeout") notice = "请重新连接 Wi-Fi";
        SessionEnded?.Invoke(failedAt ?? action, needsPairing, cancelled);
        if (!Visible) ScheduleMemoryTrim();
    }

    internal void Quit()
    {
        quitWhenStopped = true;
        Run(() =>
        {
            if (session.HasValue) RequestStop();
            if (pairing is { HasExited: false }) pairing.Kill();
            RefreshState();
        });
    }

    private void Run(Action action)
    {
        try { action(); }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223) { detail.Text = notice = "已取消授权"; }
        catch (Exception error) when (error is IOException or InvalidOperationException or Win32Exception or UnauthorizedAccessException or
            InvalidDataException or System.Security.Cryptography.CryptographicException)
        { detail.Text = notice = "操作失败，请重试"; }
    }

    private static string? Value(JsonElement? data, string name) =>
        data is { ValueKind: JsonValueKind.Object } json && json.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool HasTarget() => File.Exists(ProductStorage.TargetFile);

    private static bool HasPairing() => HasTarget() &&
        File.Exists(Path.Combine(ProductStorage.Pairing, "binding.dpapi")) &&
        File.Exists(Path.Combine(ProductStorage.Pairing, "identity.dpapi"));

    private static TableLayoutPanel Row(SizeType first, float firstWidth, SizeType second, float secondWidth)
    {
        var row = Stack(0);
        row.ColumnCount = 2;
        row.ColumnStyles.Clear();
        row.ColumnStyles.Add(new ColumnStyle(first, firstWidth));
        row.ColumnStyles.Add(new ColumnStyle(second, secondWidth));
        return row;
    }

    // Buffer each layout locally. WS_EX_COMPOSITED on the rounded form can
    // lose the page background and footer when the tray shows a hidden window.
    private sealed class BufferedLayout : TableLayoutPanel
    {
        internal BufferedLayout() => DoubleBuffered = true;
    }

    private static TableLayoutPanel Stack(int padding) => new BufferedLayout()
    {
        AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1,
        ColumnStyles = { new ColumnStyle(SizeType.Percent, 100) },
        Margin = Padding.Empty, Padding = new Padding(padding), GrowStyle = TableLayoutPanelGrowStyle.AddRows
    };

    private void Add(TableLayoutPanel parent, Control control, int bottom = 0)
    {
        int row = parent.RowCount++;
        parent.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        control.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        control.Margin = new Padding(0, 0, 0, LogicalToDeviceUnits(bottom));
        parent.Controls.Add(control, 0, row);
    }

    private static void WrapText(TableLayoutPanel parent, int width)
    {
        int outerWidth = Math.Max(1, width + parent.Padding.Horizontal);
        if (parent.MaximumSize.Width != outerWidth) parent.MaximumSize = new Size(outerWidth, 0);
        foreach (Control control in parent.Controls)
        {
            int available = width;
            if (parent.ColumnCount == 3 && parent.GetColumn(control) == 0)
                foreach (Control trailing in parent.Controls)
                    if (trailing.Visible && parent.GetColumn(trailing) > 0) available -= trailing.Width;
            if (parent.ColumnCount == 2 && parent.GetColumn(control) == 1 && parent.ColumnStyles[0].SizeType == SizeType.Absolute)
                available -= (int)parent.ColumnStyles[0].Width;
            if (control is TableLayoutPanel nested) WrapText(nested, available - nested.Padding.Horizontal);
            else if (control is Label label && label.MaximumSize.Width != Math.Max(1, available))
                label.MaximumSize = new Size(Math.Max(1, available), 0);
        }
    }

    private static Label TextLabel(string text, float size, bool bold = false) => new()
    {
        Text = text, AutoSize = true, UseMnemonic = false, Margin = Padding.Empty,
        Font = new Font(PopupTheme.Typeface, size, bold ? FontStyle.Bold : FontStyle.Regular)
    };

}
