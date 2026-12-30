namespace CommShare.Desktop;

internal sealed class TrayApplication : ApplicationContext
{
    private readonly SharingWindow popup;
    private readonly ShellIndicator network = new();
    private readonly QuickTileChannel tile;
    private readonly AutoConnectCoordinator autoConnect;
    private readonly Icon appIcon = SignalArtwork.TrayIcon(SystemInformation.SmallIconSize);
    private readonly NotifyIcon tray;
    private DateTime dismissedAt;
    private Point? menuOrigin;
    private int popupRequest;

    private readonly bool connectAtLogin;
    private readonly RegisteredWaitHandle activation;

    internal TrayApplication(bool atLogin, WaitHandle activate)
    {
        connectAtLogin = atLogin;
        tray = new NotifyIcon { Icon = appIcon, Text = "通信共享未连接", Visible = true };
        var wifi = new WifiRadio();
        popup = new SharingWindow(wifi.EnsureAsync) { Icon = appIcon };
        tile = new QuickTileChannel(extended => extended ? popup.QuickTileWithTraffic : popup.QuickTileState, TileRequested);
        autoConnect = new AutoConnectCoordinator(
            CommShareSettings.ConnectionMode,
            canUseSavedPhone: () => popup.CanUseSavedPhone,
            grantReady: () => popup.IsGrantReady,
            hasActiveSession: () => popup.IsSessionActive,
            needsUnboundDiscovery: () => popup.NeedsUnboundDiscovery,
            startAutoSharing: requireProof => popup.StartAutoSharing(requireProof),
            onUnboundCandidate: candidate => popup.SetBackgroundAccountCandidate(candidate),
            ensureWifi: wifi.EnsureAsync,
            invokeUi: action =>
            {
                if (!popup.IsDisposed && popup.IsHandleCreated)
                {
                    try { popup.BeginInvoke(action); }
                    catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException) { }
                }
            });
        popup.SessionReady += autoConnect.NotifyConnected;
        popup.NetworkChanged += notice => NetworkNotifications.Show(notice, tray, RequestPopup,
            HwCommShare.Independent.ProductStorage.Root);
        popup.SessionEnded += autoConnect.NotifySessionEnd;
        popup.ManualStopRequested += autoConnect.NotifyManualStop;
        popup.ManualStartRequested += autoConnect.NotifyManualStart;
        popup.PairingCompleted += autoConnect.NotifyPairingCompleted;
        popup.LidChanged += autoConnect.NotifyLidChanged;
        popup.CheckNetworkBeforeRetry = autoConnect.Mode == AutoConnectMode.Offline;
        var menu = new ContextMenuStrip { ShowImageMargin = false, ShowCheckMargin = true, Padding = new Padding(6) };
        menu.Items.Add("通信共享", null, async (_, _) => await ShowPopupAsync(menuOrigin));
        var offline = new ToolStripMenuItem("无网时连接已配对手机")
        {
            ToolTipText = "开盖、唤醒或断网时自动连接，可能使用手机流量。与同账号自动连接二选一。"
        };
        offline.Click += async (_, _) => await ToggleModeAsync(AutoConnectMode.Offline);
        menu.Items.Add(offline);
        var autoAccount = new ToolStripMenuItem("同账号自动连接");
        autoAccount.Click += async (_, _) => await ToggleModeAsync(AutoConnectMode.SameAccount);
        menu.Items.Add(autoAccount);
        var login = new ToolStripMenuItem("登录后自动连接");
        login.Click += (_, _) =>
        {
            if (!LoginConnection.TrySet(!login.Checked))
                tray.ShowBalloonTip(3000, "通信共享", "无法更改登录启动设置", ToolTipIcon.Warning);
        };
        menu.Items.Add(login);
        menu.Items.Add("退出", null, (_, _) => Exit());
        foreach (ToolStripItem item in menu.Items) item.Padding = new Padding(10, 6, 10, 6);
        tray.ContextMenuStrip = menu;
        _ = menu.Handle;
        _ = popup.Handle;
        activation = ThreadPool.RegisterWaitForSingleObject(activate, (_, _) => RequestPopup(),
            null, Timeout.Infinite, executeOnlyOnce: false);
        PopupControls.ApplyWindowFrame(menu, PopupTheme.Current, smallCorners: true);
        menu.Opening += (_, _) =>
        {
            menuOrigin = Cursor.Position;
            offline.Checked = autoConnect.Mode == AutoConnectMode.Offline;
            offline.Enabled = offline.Checked || popup.CanUseSavedPhone;
            autoAccount.Checked = autoConnect.Mode == AutoConnectMode.SameAccount;
            login.Text = offline.Checked ? "登录后自动启动" : "登录后自动连接";
            login.Checked = LoginConnection.Enabled;
            login.Enabled = login.Checked || popup.CanUseSavedPhone;
            ApplyTheme();
        };
        tray.MouseClick += async (_, args) =>
        {
            if (args.Button != MouseButtons.Left) return;
            if (popup.Visible) popup.Hide();
            else if ((DateTime.UtcNow - dismissedAt).TotalMilliseconds > SystemInformation.DoubleClickTime)
                await ShowPopupAsync(Cursor.Position);
        };
        popup.Deactivate += (_, _) =>
        {
            if (Environment.TickCount64 - popup.LastShownTick < 220) return;
            if (popup.ContainsFocus || popup.OwnsDialog || popup.ChoosingPhone) return;
            popup.Hide();
            dismissedAt = DateTime.UtcNow;
        };
        popup.TrayStatusChanged += (status, label) =>
        {
            network.UpdateSignal(status);
            string text = "通信共享" + label;
            if (tray.Text != text) tray.Text = text;
        };
        popup.ReadyToExit += ExitThread;
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += ThemeChanged;
        Application.Idle += PrepareOnLaunch;
    }

    private async Task ToggleModeAsync(AutoConnectMode mode)
    {
        if (autoConnect.Mode == mode) mode = AutoConnectMode.Off;
        if (!CommShareSettings.TrySetMode(mode))
        {
            tray.ShowBalloonTip(3000, "通信共享", "无法保存自动连接设置", ToolTipIcon.Warning);
            return;
        }
        popup.CheckNetworkBeforeRetry = mode == AutoConnectMode.Offline;
        autoConnect.SetMode(mode);
        if (mode == AutoConnectMode.Offline && popup.CanUseSavedPhone && !popup.IsGrantReady)
        {
            await popup.PrepareSharingAsync();
            if (popup.IsGrantReady) autoConnect.NotifyGrantReady();
        }
    }

    private async void PrepareOnLaunch(object? sender, EventArgs args)
    {
        Application.Idle -= PrepareOnLaunch;
        _ = tile.RunAsync();
        if (!connectAtLogin) await ShowPopupAsync();
        if (popup.IsDisposed) return;
        if (popup.CanUseSavedPhone && NpcapSetup.Installed)
        {
            if (connectAtLogin && autoConnect.Mode != AutoConnectMode.Offline) await popup.ConnectSavedPhoneAsync(atLogin: true);
            else await popup.PrepareSharingAsync();
        }
        else if (connectAtLogin && !NpcapSetup.Installed)
            tray.ShowBalloonTip(5000, "通信共享", "请打开通信共享面板安装 Npcap。", ToolTipIcon.Info);
        autoConnect.Start();
    }

    private async void TileRequested(bool start)
    {
        if (popup.IsDisposed || popup.OwnsDialog) return;
        if (popup.InvokeRequired)
        {
            try { popup.BeginInvoke(() => TileRequested(start)); }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException) { }
            return;
        }
        if (!start) popup.DeactivateFromTile();
        else if (popup.IsSessionActive || popup.CanUseSavedPhone) await popup.ActivateFromTileAsync();
        else await ShowPopupAsync();
    }

    private void ThemeChanged(object sender, Microsoft.Win32.UserPreferenceChangedEventArgs args)
    {
        if (!popup.IsDisposed && tray.ContextMenuStrip is { IsHandleCreated: true, IsDisposed: false } menu)
            menu.BeginInvoke(ApplyTheme);
    }

    private PopupTheme? theme;

    private void ApplyTheme()
    {
        if (popup.IsDisposed || tray.ContextMenuStrip is not { IsDisposed: false } menu) return;
        var colors = PopupTheme.Current;
        if (colors == theme) return;
        theme = colors;
        menu.BackColor = colors.Card;
        menu.ForeColor = colors.Text;
        menu.Renderer = new PopupMenuRenderer(colors);
        PopupControls.ApplyWindowFrame(menu, colors, smallCorners: true);
        popup.ApplyTheme(colors);
    }

    private void RequestPopup()
    {
        try { popup.BeginInvoke(async () => { if (!popup.IsDisposed && !popup.OwnsDialog) await ShowPopupAsync(); }); }
        catch (InvalidOperationException) { } // The tray was closed during activation.
    }

    private async Task ShowPopupAsync(Point? click = null)
    {
        int request = ++popupRequest;
        var tooltip = tray.Text;
        var fallback = click ?? Cursor.Position;
        var icon = Rectangle.Empty;
        try
        {
            icon = await Task.Run(() => ShellLayout.FindAppIcon(tooltip, click))
                .WaitAsync(TimeSpan.FromMilliseconds(click.HasValue ? 50 : 200));
        }
        catch (Exception ex) when (ex is TimeoutException or System.Runtime.InteropServices.COMException
            or InvalidOperationException or UnauthorizedAccessException or ArgumentException or InvalidCastException
            or System.Runtime.InteropServices.InvalidComObjectException or NotSupportedException) { }
        if (popup.IsDisposed || popup.OwnsDialog || request != popupRequest) return;
        if (icon.IsEmpty) icon = new Rectangle(fallback, new Size(1, 1));
        ApplyTheme();
        popup.FitTo(Screen.FromRectangle(icon).WorkingArea, icon);
        popup.ShowAnimated();
    }

    private void Exit()
    {
        popup.Quit();
    }

    protected override void ExitThreadCore()
    {
        activation.Unregister(null);
        Application.Idle -= PrepareOnLaunch;
        Microsoft.Win32.SystemEvents.UserPreferenceChanged -= ThemeChanged;
        tray.Visible = false;
        tray.ContextMenuStrip?.Dispose();
        tray.Dispose();
        autoConnect.Dispose();
        tile.Dispose();
        network.Dispose();
        popup.Dispose();
        appIcon.Dispose();
        base.ExitThreadCore();
    }

}
