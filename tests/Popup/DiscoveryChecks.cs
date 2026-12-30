using CommShare.Desktop;
using HwCommShare.Independent;

namespace CommShare;

internal static partial class PopupChecks
{
    private sealed class TestSearch : IPhoneDiscovery
    {
        internal int Starts;
        internal NearbyDevice[] Found = [];
        internal bool Searching, Failed;
        public void SeedAccountCandidate(NearbyDevice? candidate) { }
        public void Start() { Starts++; Found = []; Searching = true; Failed = false; }
        public void Stop() => Searching = false;
        public (NearbyDevice[], bool, bool) Snapshot() => (Found, Searching, Failed);
        public void Dispose() { }
    }

    private static void CheckDiscovery(string path, bool capture)
    {
        Directory.CreateDirectory(path);
        var search = new TestSearch();
        int wifiChecks = 0;
        var power = new TaskCompletionSource<WifiReadiness>();
        using var grant = new SharingGrant();
        grant.PrepareAsync().GetAwaiter().GetResult();
        using var popup = new SharingWindow(grant, token =>
        {
            wifiChecks++;
            return power.Task.WaitAsync(token);
        }, search);
        File.WriteAllText(ProductStorage.TargetNameFile, "我的 Pura 80 Pro");
        popup.ApplyTheme(PopupTheme.Dark);
        var work = Screen.PrimaryScreen!.WorkingArea;
        int center = work.Left + work.Width * 2 / 3;
        var trayIcon = new Rectangle(center - 16, work.Bottom + 2, 32, 32);
        popup.FitTo(work, trayIcon);
        popup.ShowAnimated();
        Pump(310);
        var bounds = popup.Bounds;
        int gap = popup.LogicalToDeviceUnits(8);
        if (bounds.Left + bounds.Width / 2 != center || bounds.Bottom != work.Bottom - gap)
            throw new Exception("Popup was not centered over the tray icon.");
        var viewport = popup.Controls.OfType<Panel>().Single();
        var picker = Descendants(popup).OfType<DevicePicker>().Single();
        void Save(string name)
        {
            if (capture) CaptureWindow(popup, Path.Combine(path, name + ".png"));
        }
        var trace = new List<string> { "stage,elapsed,height,bottom" };
        void Animate(string stage, string button)
        {
            var heights = new HashSet<int> { popup.Height };
            var clock = System.Diagnostics.Stopwatch.StartNew();
            void Record(object? _, EventArgs args)
            {
                heights.Add(popup.Height);
                trace.Add($"{stage},{clock.ElapsedMilliseconds},{popup.Height},{popup.Bottom}");
            }
            popup.SizeChanged += Record;
            FindButton(popup, button).PerformClick();
            bool sampled = false;
            do
            {
                Application.DoEvents();
                if (popup.Width != bounds.Width || popup.Bottom != bounds.Bottom || popup.Left != bounds.Left ||
                    viewport.HorizontalScroll.Visible || viewport.VerticalScroll.Visible)
                    throw new Exception($"Placement or scroll changed during {stage}.");
                if (!sampled && clock.ElapsedMilliseconds >= 100 && capture)
                {
                    sampled = true;
                    DwmFlush();
                    Save(stage + "-mid");
                }
                Thread.Sleep(4);
            } while (clock.ElapsedMilliseconds < 320);
            popup.SizeChanged -= Record;
            Present();
            Save(stage);
            Console.WriteLine($"{stage}: {heights.Count} heights, {heights.First()} -> {popup.Height}");
            if (UiMotion.Enabled && heights.Count < 4) throw new Exception($"Abrupt height change in {stage}.");
        }
        Save("paired");
        Animate("confirm", "更换手机");
        Animate("cancel", "取消");
        if (popup.Bounds != bounds) throw new Exception("Cancel did not return to the original placement.");
        FindButton(popup, "更换手机").PerformClick();
        Pump(65);
        FindButton(popup, "取消").PerformClick();
        Pump(290);
        if (popup.Bounds != bounds || popup.Controls.OfType<PopupResizeSurface>().Single().Visible)
            throw new Exception("Reversing an unfinished height transition left an overlay or incorrect bounds.");
        FindButton(popup, "更换手机").PerformClick();
        Pump(300);
        Animate("searching", "清除配对");
        if (wifiChecks != 1 || search.Starts != 0) throw new Exception("Discovery did not wait for the radio.");
        power.SetResult(WifiReadiness.Enabled);
        Pump(100);
        if (search.Starts != 1) throw new Exception("Discovery did not start after enabling Wi-Fi.");
        var pair = FindButton(popup, "配对");
        var retry = FindButton(popup, "重新搜索");
        var stable = (popup.Bounds, picker.Bounds, pair.Bounds, retry.Bounds);
        void Check(bool enabled, string stage)
        {
            Pump(570);
            if (!picker.Visible || !pair.Visible || pair.Enabled != enabled ||
                (popup.Bounds, picker.Bounds, pair.Bounds, retry.Bounds) != stable ||
                viewport.VerticalScroll.Visible || viewport.HorizontalScroll.Visible)
                throw new Exception($"Picker/buttons jumped or incorrect enabled state during {stage}.");
            Save(stage);
        }
        Check(false, "empty");
        var one = new NearbyDevice("我的 Pura 80 Pro", "00:00:00:00:00:01") { AccountCandidate = true };
        var two = new NearbyDevice("华为 Mate 70", "00:00:00:00:00:02");
        search.Found = [one, two];
        Check(true, "devices");
        if (picker.SelectedItem != one) throw new Exception("Missing account default.");
        if (capture)
        {
            picker.PerformClick();
            Pump(200);
            var point = picker.PointToScreen(new Point(40, -30));
            if (!picker.DroppedDown || Control.FromHandle(WindowFromPoint(point)) is not ContextMenuStrip menu)
                throw new Exception("The themed menu did not open above the picker.");
            CaptureWindow(menu, Path.Combine(path, "dropdown.png"));
            menu.Items[1].PerformClick();
            menu.Close();
            Pump(100);
            search.Found = [one with { Name = "华为 Pura 80" }, two];
            Check(true, "selected");
            if (picker.SelectedItem != two) throw new Exception("Discovery replaced the explicit selection.");
        }
        retry.PerformClick();
        Check(false, "rescan");
        search.Searching = false;
        search.Failed = true;
        Check(false, "disabled");
        popup.ApplyTheme(PopupTheme.Light);
        search.Found = [one];
        Check(true, "light");
        if (wifiChecks != 2 || search.Starts != 2) throw new Exception("Rescan bypassed radio checks.");
        popup.FitTo(work, new Rectangle(work.Left, work.Bottom, 16, 16));
        if (popup.Left != work.Left + gap) throw new Exception("Popup overflowed the left edge.");
        popup.FitTo(work, new Rectangle(work.Right - 16, work.Bottom, 16, 16));
        if (popup.Right != work.Right - gap) throw new Exception("Popup overflowed the right edge.");
        popup.FitTo(work, new Rectangle(center - 16, work.Top - 32, 32, 32));
        if (popup.Top != work.Top + gap || popup.Left + popup.Width / 2 != center)
            throw new Exception("Top taskbar placement failed.");
        var overflow = new Rectangle(center - 16, work.Bottom - 80, 32, 32);
        popup.FitTo(work, overflow);
        if (popup.Bottom != overflow.Top - gap || popup.Left + popup.Width / 2 != center)
            throw new Exception("Overflow icon anchor was ignored.");
        File.WriteAllLines(Path.Combine(path, "changes.csv"), trace);
        Console.WriteLine($"Passed: anchored resize and stable discovery at {popup.DeviceDpi} DPI, animation={UiMotion.Enabled}.");
        popup.Hide();
    }
}
