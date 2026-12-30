using CommShare.Desktop;
using HwCommShare.Independent;

namespace CommShare;

internal static partial class PopupChecks
{
    // Native buttons on the test panel only. No input reaches a system action.
    private static void QuickPointer(Control control, Point point, uint message, bool down)
    {
        var p = control.PointToClient(point);
        SendPopupMessage(control.Handle, message, down ? 1 : 0, (p.Y << 16) | (p.X & 0xffff));
    }

    private static void CheckQuickPanel(string path, string mode)
    {
        Directory.CreateDirectory(path);
        bool live = mode == "--check-quick-live";
        if (!live) CheckQuickSession();
        var work = Screen.PrimaryScreen!.WorkingArea;
        var state = new QuickPanelState("Pura 80 Pro", true, true, false, false, true, "phone",
            new SignalFrame(4, "5G", "phone", false, Traffic.Download), new LinkUsage(12719104, 453246976), "电脑使用移动数据");
        var actions = new List<QuickAction>();
        using var monitor = new QuickSettingsHost(ProductStorage.Pairing, () => state, actions.Add);
        QuickPanelLayout anchor;
        QuickSettingsPanel view;
        nint active = ShellLayout.ActivePanel();
        if (live)
        {
            anchor = ShellLayout.MeasureQuickSettings(active) ?? throw new Exception("Open Win+A to check the companion.");
            Console.WriteLine($"Native panel: {anchor} verified={ShellLayout.IsQuickSettingsHost(active)}");
            var openWait = System.Diagnostics.Stopwatch.StartNew();
            monitor.Start();
            while (monitor.Panel is null && openWait.ElapsedMilliseconds < 3000)
            {
                Application.DoEvents();
                Thread.Sleep(10);
            }
            Console.WriteLine($"First presentation after {openWait.ElapsedMilliseconds} ms.");
            view = monitor.Panel ?? throw new Exception("No tile beside the foreground quick settings.");
            anchor = ShellLayout.MeasureQuickSettings(active) ?? throw new Exception("Lost the flyout.");
        }
        else
        {
            using var sample = new Form();
            int D(int n) => sample.LogicalToDeviceUnits(n);
            anchor = new(new Rectangle(work.Right - D(390), work.Bottom - D(410), D(368), D(398)), work, sample.DeviceDpi);
            view = new QuickSettingsPanel(QuickDock.AboveRight, _ => { }, actions.Add);
            view.ApplyTheme(true);
            view.Present(anchor, state);
        }
        using var dispose = live ? null : view;
        void Save(string stage)
        {
            Pump(220);
            Console.WriteLine($"{stage} {view.Bounds} expanded={view.Expanded}");
            if (!view.Visible || !anchor.Work.Contains(view.Bounds) || view.Bounds.IntersectsWith(anchor.Panel) ||
                (live && ShellLayout.ActivePanel() != active))
                throw new Exception("Companion lost its anchor, covered Windows, or took focus.");
            if (mode != "--check-quick-96")
                CaptureWindow(view, Path.Combine(path, stage + ".png"));
        }
        Button Target(string name) => view.Controls.OfType<Button>().Single(b => b.Visible && b.Enabled && b.AccessibleName == name);
        void Press(string name)
        {
            var part = Target(name);
            var p = part.PointToScreen(new Point(part.Width / 2, part.Height / 2));
            QuickPointer(part, p, 0x201, true);
            QuickPointer(part, p, 0x202, false);
            Pump(60);
        }
        Save("tile");
        var original = view.Bounds;
        Press("移动数据详情");
        if (!view.Expanded || actions.Count != 0) throw new Exception("Chevron did not open details separately.");
        Save("detail");
        Press("自动切换");
        Press("Wi-Fi");
        Press("移动数据");
        Press("停止共享");
        if (!actions.SequenceEqual([QuickAction.Automatic, QuickAction.Wifi, QuickAction.Phone, QuickAction.StartStop]))
            throw new Exception("Unexpected detail actions: " + string.Join(',', actions));
        actions.Clear();
        if (!live)
        {
            view.ApplyTheme(false);
            view.Present(anchor, state with { Route = "wifi", Signal = new SignalFrame(4, "5G", "wifi", false), Status = "电脑使用 Wi-Fi" });
            Save("wifi-light");
            view.Present(anchor, QuickPanelState.Empty);
            Save("pair");
            view.ApplyTheme(true);
            view.Present(anchor, state);
        }
        Press("返回");
        if (view.Bounds != original || view.Expanded) throw new Exception("Back did not restore the tile.");
        Press("恢复 Wi-Fi 优先");
        if (!actions.SequenceEqual([QuickAction.Toggle])) throw new Exception("Split control dispatched the wrong action.");
        actions.Clear();
        foreach (var partName in new[] { "恢复 Wi-Fi 优先", "移动数据详情" })
        {
            var target = Target(partName);
            var start = target.PointToScreen(new Point(target.Width / 2, target.Height / 2));
            int shift = anchor.D(partName == "恢复 Wi-Fi 优先" ? -108 : 108);
            var end = new Point(start.X + shift + anchor.D(8), start.Y + anchor.D(3));
            QuickPointer(target, start, 0x201, true);
            QuickPointer(target, end, 0x200, true);
            QuickPointer(target, end, 0x202, false);
            Pump(200);
            if (actions.Count > 0 || view.Expanded || view.Moving)
                throw new Exception("Dropping the tile dispatched a click.");
            if (view.Left != original.Left + (shift < 0 ? shift : 0))
                throw new Exception($"Drag failed: {original} + {shift}, actual={view.Bounds}.");
            if (shift < 0)
            {
                Save("moved");
                if (live)
                {
                    var saved = File.ReadAllText(Path.Combine(ProductStorage.Pairing, "quick-tile.position"));
                    if (saved != nameof(QuickDock.AboveCenter)) throw new Exception("Dock not saved.");
                    view.Dismiss();
                    monitor.Refresh();
                    if (!view.Visible || view.DockedAt != QuickDock.AboveCenter) throw new Exception("Lost dock on reopen.");
                    Save("reopened");
                }
            }
        }
        Console.WriteLine($"Win+A companion: {anchor.Dpi} DPI, {actions.Count} drag actions, dock={view.DockedAt}, live={live}.");
    }

    private static void CheckQuickSession()
    {
        foreach (int dpi in new[] { 96, 120, 144, 192, 240 })
        {
            int D(int dip) => (int)Math.Round(dip * dpi / 96d);
            var area = new Rectangle(-D(1440), 0, D(1440), D(900));
            var panel = new Rectangle(-D(912), D(480), D(384), D(410));
            var screen = new QuickPanelLayout(panel, area, dpi);
            foreach (var dock in Enum.GetValues<QuickDock>())
            {
                var tile = screen.Place(dock, false);
                var detail = screen.Place(dock, true);
                var center = new Point(tile.Bounds.Left + tile.Bounds.Width / 2, tile.Bounds.Top + tile.Bounds.Height / 2);
                if (tile.Dock != dock || tile.Bounds.IsEmpty || detail.Bounds.IsEmpty ||
                    screen.Place(QuickDock.AboveRight, false, center).Dock != dock ||
                    !area.Contains(detail.Bounds) || panel.IntersectsWith(detail.Bounds))
                    throw new Exception($"Invalid placement: {dpi} DPI {dock}.");
            }
            var shortScreen = screen with { Panel = panel with { Y = D(50), Height = D(840) } };
            if (shortScreen.Place(QuickDock.AboveRight, true).Dock != QuickDock.LeftTop)
                throw new Exception("No room above the flyout, expected side placement.");
            if (!(screen with { Work = panel }).Place(QuickDock.AboveRight, false).Bounds.IsEmpty)
                throw new Exception("Must not cover a Windows control if the monitor is too small.");
        }
        static LinkUsage? Read(string json) => LinkUsage.Read(System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(json));
        if (Read("""{"nat":{"Outbound":22,"Inbound":48}}""") != null ||
            Read("""{"nat":{"OutboundPayloadBytes":-3,"InboundPayloadBytes":100}}""") != null ||
            new LinkUsage(512, 512).Total != "1 KB" || new LinkUsage(long.MaxValue, long.MaxValue).Total != "16 EB")
            throw new Exception("Invalid, unavailable or large traffic counts handled incorrectly.");

        File.WriteAllText(ProductStorage.TargetNameFile, "Pura 80 Pro");
        using var grant = new SharingGrant();
        grant.PrepareAsync().GetAwaiter().GetResult();
        using var popup = new SharingWindow(grant, _ => Task.FromResult(WifiReadiness.Unchanged), new TestSearch());
        _ = popup.Handle;
        void Check(string route, bool mobile, long sent, long received)
        {
            popup.ApplyTheme(PopupTheme.Dark);
            var snapshot = popup.QuickPanel;
            if (!snapshot.Ready || snapshot.Route != route || snapshot.Mobile != mobile ||
                snapshot.Usage != new LinkUsage(sent, received) || snapshot.Device != "Pura 80 Pro")
                throw new Exception($"Unexpected quick status: {snapshot}.");
        }
        popup.ActivateFromTileAsync().GetAwaiter().GetResult();
        Check("phone", true, 0, 0);
        SharingGrant.AdvanceCounters(Traffic.Upload);
        Check("phone", true, 256, 0);
        SharingGrant.AdvanceCounters(Traffic.Download);
        Check("phone", true, 256, 2048);
        popup.SelectQuickRoute("wifi");
        popup.SelectQuickRoute("invalid");
        Check("wifi", false, 256, 2048);
        popup.SelectQuickRoute("phone");
        Check("phone", true, 256, 2048);
        popup.DeactivateFromTile();
        SharingGrant.WriteStatus("auto", "wifi-online");
        Check("auto", false, 256, 2048);
        SharingGrant.WriteStatus("auto", "wifi-limited");
        Check("auto", true, 256, 2048);
        popup.DeactivateFromTile();
        Check("wifi", false, 256, 2048);
        popup.StopFromTile();
        SharingGrant.AdvanceCounters(Traffic.Download);
        SharingGrant.Finish();
        popup.ApplyTheme(PopupTheme.Dark);
        if (popup.QuickPanel.Started || popup.QuickPanel.Usage != new LinkUsage(256, 4096))
            throw new Exception("Last usage was not retained after stopping.");
        popup.ActivateFromTileAsync().GetAwaiter().GetResult();
        Check("phone", true, 0, 0);
        popup.StopFromTile();
        SharingGrant.Finish();
        popup.ApplyTheme(PopupTheme.Dark);
        var messages = new List<NetworkNotice>();
        popup.NetworkChanged += messages.Add;
        SharingGrant.DelayConnection = true;
        void Failure(string stage, int? code, string action, string expected, bool hint)
        {
            messages.Clear();
            popup.ActivateFromTileAsync().GetAwaiter().GetResult();
            SharingGrant.Fail(stage, code, action);
            popup.ApplyTheme(PopupTheme.Dark);
            if (popup.QuickPanel.Status != expected ||
                (hint ? !messages.SequenceEqual([NetworkNotice.CheckPhoneWifi]) : messages.Count > 0))
                throw new Exception($"Incorrect failure advice: {stage} / {action}, {popup.QuickPanel.Status}.");
        }
        Failure("direct-rejected", -426114923, "sharing", NetworkNotifications.PhoneWifiHint, true);
        Failure("phone-join", null, "sharing", NetworkNotifications.PhoneWifiHint, true);
        Failure("interface-timeout", null, "sharing", NetworkNotifications.PhoneWifiHint, true);
        Failure("direct-rejected", -426114923, "wifi-off", "请开启电脑 Wi-Fi", false);
        Failure("mobile-rejected", 2, "sharing", "请关闭手机热点", false);
        Failure("bluetooth", null, "sharing", "请检查手机蓝牙", false);
        SharingGrant.DelayConnection = false;
        Console.WriteLine("Passed dock geometry, real popup actions, isolated counters, last totals and session reset.");
    }
}
