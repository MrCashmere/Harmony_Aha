using System.Runtime.InteropServices;
using CommShare.Desktop;
using HwCommShare.Independent;

namespace CommShare;

// Run on an unlocked Windows desktop. DrawToBitmap repaints the controls and
// hides the missing pixels produced by the second native ShowWindow.
internal static class PopupChecks
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args is ["--verify-taskbar"])
        {
            ApplicationConfiguration.Initialize();
            if (!ShellLayout.IsNetworkGlyph('\uEC3F') || !ShellLayout.IsNetworkGlyph('\uE839') ||
                !ShellLayout.IsNetworkGlyph('\uF384') || !ShellLayout.IsNetworkGlyph('\uEB60') ||
                ShellLayout.IsNetworkGlyph('\uE74F'))
                throw new Exception("ShellLayout.IsNetworkGlyph classification failed.");
            var area = ShellLayout.FindNetwork();
            if (area.IsEmpty) throw new Exception("ShellLayout.FindNetwork returned empty bounds on live taskbar.");
            using var indicator = new ShellIndicator();
            indicator.UpdateSignal(SignalFrame.ForSession(true, false, "phone", new(4, -60, "5G"), 0, false));
            var wait = System.Diagnostics.Stopwatch.StartNew();
            while (!indicator.Visible && wait.Elapsed < TimeSpan.FromSeconds(3))
            {
                Application.DoEvents();
                Thread.Sleep(25);
            }
            bool visible = indicator.Visible;
            var actual = indicator.Bounds;
            if (!visible || actual != area)
                throw new Exception($"ShellIndicator failed to present over taskbar glyph: visible={visible} actual={actual} expected={area}");
            // Simulate taskbar hover/click raise and verify indicator remains visible over the tray glyph.
            nint tray = ShellLayout.FindWindow("Shell_TrayWnd", null);
            SetWindowPos(tray, -1, 0, 0, 0, 0, 0x0013); // HWND_TOPMOST | SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE
            var zWait = System.Diagnostics.Stopwatch.StartNew();
            while (zWait.Elapsed < TimeSpan.FromMilliseconds(400))
            {
                Application.DoEvents();
                Thread.Sleep(25);
            }
            if (!indicator.Visible)
                throw new Exception("ShellIndicator failed to remain visible after taskbar raise.");
            indicator.UpdateSignal(SignalFrame.ForSession(true, false, "wifi", new(4, -60, "5G"), 0, false));
            Application.DoEvents();
            if (indicator.Visible) throw new Exception("ShellIndicator did not hide when switching back to Wi-Fi.");
            Console.WriteLine($"Taskbar overlay live verification passed: area={area} shownOnPhone=true stayedAboveTray=true hiddenOnWifi=true");
            return;
        }
        if (args is ["--account-scan"])
        {
            // Explicit device check. Do not create or change a pairing.
            using var discovery = new PhoneDiscovery();
            discovery.Start();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                var snapshot = discovery.Snapshot();
                int count = snapshot.Devices.Count(p => p.AccountCandidate);
                if (count > 0 || clock.Elapsed >= TimeSpan.FromSeconds(25))
                {
                    Console.WriteLine($"phones={snapshot.Devices.Length} accountCandidates={count} failed={snapshot.Failed} elapsedMs={clock.ElapsedMilliseconds}");
                    Environment.ExitCode = count > 0 && snapshot.Devices[0].AccountCandidate ? 0 : 1;
                    return;
                }
                Thread.Sleep(50);
            }
        }
        if (args is ["--capture-ui", var outDir])
        {
            ApplicationConfiguration.Initialize();
            Directory.CreateDirectory(outDir);
            var captureRoot = ProductStorage.Pairing;
            try
            {
                File.WriteAllText(ProductStorage.TargetFile, "synthetic");
                File.WriteAllText(ProductStorage.TargetNameFile, "测试手机 Alpha 01");
                File.WriteAllText(Path.Combine(captureRoot, "identity.dpapi"), "");
                File.WriteAllText(Path.Combine(captureRoot, "binding.dpapi"), "");
                NpcapSetup.Installed = false;
                using var popup = new SharingWindow();
                popup.ApplyTheme(PopupTheme.Dark);
                popup.FitTo(Screen.PrimaryScreen!.WorkingArea);
                popup.ShowAnimated();
                Pump(280);
                if (!popup.Visible) throw new Exception("ShowAnimated left SharingWindow hidden.");
                var computer = Descendants(popup).OfType<Label>().Single(l => l.Text == "我的电脑");
                if (!computer.Visible || computer.Width < computer.PreferredWidth ||
                    !popup.ClientRectangle.Contains(popup.RectangleToClient(computer.RectangleToScreen(computer.ClientRectangle))))
                    throw new Exception("The header must show the computer label completely.");
                var install = FindButton(popup, "安装 Npcap");
                var share = FindButton(popup, "开始共享");
                if (!install.Visible || !install.Enabled || share.Enabled || popup.IsGrantReady)
                    throw new Exception("Driver prompt or sharing guard missing.");
                CaptureWindow(popup, Path.Combine(outDir, "popup-driver.png"));
                install.PerformClick();
                Pump(250);
                if (install.Visible || !share.Enabled || popup.IsGrantReady)
                    throw new Exception("Installing the driver should enable sharing without requesting elevation.");
                share.PerformClick();
                Pump(280);
                if (!popup.IsGrantReady || !popup.IsSessionActive)
                    throw new Exception("One click should prepare and start sharing.");
                CaptureWindow(popup, Path.Combine(outDir, "popup-active-phone-dark.png"));

                void CheckRoute(string choice, string status)
                {
                    var options = Descendants(popup).OfType<RouteOption>().Where(o => o.Visible).ToArray();
                    if (options.Length != 3 || options.Single(o => o.Checked).Route != choice ||
                        !Descendants(popup).OfType<Label>().Any(l => l.Visible && l.Text == status) ||
                        options.Any(o => !popup.ClientRectangle.Contains(popup.RectangleToClient(o.RectangleToScreen(o.ClientRectangle)))))
                        throw new Exception($"Unexpected or clipped route selector: {choice}, {status}");
                }
                void Choose(string choice)
                {
                    Descendants(popup).OfType<RouteOption>().Single(o => o.Route == choice).PerformClick();
                    Pump(250);
                }
                CheckRoute("auto", "电脑使用移动数据");
                Choose("wifi");
                CheckRoute("wifi", "电脑使用 Wi-Fi");
                CaptureWindow(popup, Path.Combine(outDir, "popup-active-wifi-dark.png"));
                Choose("phone");
                CheckRoute("phone", "电脑使用移动数据");
                SharingGrant.AdvanceCounters();
                Pump(300);
                if ((popup.QuickTileWithTraffic & 0x88) != 0x88 || (popup.QuickTileState & 0x88) != 0)
                    throw new Exception("The extended tile must show both directions without changing the legacy byte.");
                CaptureWindow(popup, Path.Combine(outDir, "popup-traffic-dark.png"));
                Choose("auto");
                CheckRoute("auto", "电脑使用移动数据");
                popup.ApplyTheme(PopupTheme.Light);
                Pump(280);
                CaptureWindow(popup, Path.Combine(outDir, "popup-active-phone-light.png"));
                popup.Hide();
                Console.WriteLine($"Captured active UI screenshots in {outDir} at {popup.DeviceDpi} DPI.");
            }
            finally
            {
                foreach (string file in Directory.EnumerateFiles(captureRoot)) File.Delete(file);
                Directory.Delete(captureRoot);
            }
            return;
        }
        ApplicationConfiguration.Initialize();
        var root = ProductStorage.Pairing;
        try
        {
            File.WriteAllText(ProductStorage.TargetFile, "synthetic");
            File.WriteAllText(Path.Combine(root, "identity.dpapi"), "");
            File.WriteAllText(Path.Combine(root, "binding.dpapi"), "");
            using var popup = new SharingWindow();
            const int ExtendedStyle = -20, NoActivate = 0x08000000;
            SetWindowLong(popup.Handle, ExtendedStyle, GetWindowLong(popup.Handle, ExtendedStyle) | NoActivate);
            if (args is ["--check-wake"])
            {
                WakeChecks.Run(popup);
                return;
            }
            popup.ConnectSavedPhoneAsync().GetAwaiter().GetResult();
            foreach (var theme in new[] { PopupTheme.Dark, PopupTheme.Light })
            {
                popup.ApplyTheme(theme);
                for (int pass = 0; pass < 2; pass++)
                {
                    popup.FitTo(Screen.PrimaryScreen!.WorkingArea);
                    popup.Show();
                    Present();
                    CheckFrame(popup, theme);
                    popup.Hide();
                    Present();
                }
            }
            Console.WriteLine($"Popup first show and reopen passed in both themes at {popup.DeviceDpi} DPI.");
        }
        finally
        {
            foreach (string file in Directory.EnumerateFiles(root)) File.Delete(file);
            Directory.Delete(root);
        }
    }

    private static IEnumerable<Control> Descendants(Control root)
    {
        foreach (Control child in root.Controls)
        {
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }

    private static Button FindButton(Control root, string text)
    {
        var pending = new Queue<Control>();
        pending.Enqueue(root);
        while (pending.TryDequeue(out var current))
        {
            if (current is Button button && button.Text == text) return button;
            foreach (Control child in current.Controls) pending.Enqueue(child);
        }
        throw new Exception($"Missing button {text}.");
    }

    private static void Pump(int ms)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            Application.DoEvents();
            Thread.Sleep(16);
        }
        Present();
    }

    private static void CaptureWindow(SharingWindow popup, string path)
    {
        var screen = SystemInformation.VirtualScreen;
        var rect = popup.Bounds;
        rect.Intersect(screen);
        using var bmp = new Bitmap(rect.Width, rect.Height);
        using (var g = Graphics.FromImage(bmp))
            g.CopyFromScreen(rect.Location, Point.Empty, rect.Size);
        bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }

    private static void Present()
    {
        Application.DoEvents();
        DwmFlush();
        Application.DoEvents();
        DwmFlush();
    }

    private static void CheckFrame(SharingWindow popup, PopupTheme theme)
    {
        var page = popup.Controls[0].Controls[0];
        var header = page.Controls[0];
        var area = header.RectangleToScreen(header.ClientRectangle);
        var center = new Point(area.Left + area.Width / 2, area.Top + area.Height / 2);
        if (!popup.Bounds.Contains(area) || GetAncestor(WindowFromPoint(center), 2) != popup.Handle)
            throw new Exception("The desktop must fully expose the popup header.");
        // The header contains the canvas in its margins and the computer icon
        // and name inside. A blank or unpainted footer must fail even if layout ran.
        using var pixels = new Bitmap(area.Width, area.Height);
        using (var graphics = Graphics.FromImage(pixels))
            graphics.CopyFromScreen(area.Location, Point.Empty, area.Size);
        int text = 0, canvas = 0;
        for (int y = 0; y < pixels.Height; ++y)
        for (int x = 0; x < pixels.Width; ++x)
        {
            var color = pixels.GetPixel(x, y);
            float difference = Math.Abs(color.GetBrightness() - theme.Canvas.GetBrightness());
            if (difference < .02f) canvas++;
            if (difference > .32f) text++;
        }
        if (canvas < area.Width * area.Height / 2 || text < popup.LogicalToDeviceUnits(30))
            throw new Exception("Missing popup background or computer details.");
    }

    [DllImport("user32.dll")] private static extern int GetWindowLong(nint hwnd, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(nint hwnd, int index, int value);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, int flags);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint hwnd, uint flags);
    [DllImport("dwmapi.dll")] private static extern int DwmFlush();
}
