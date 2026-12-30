using CommShare.Desktop;
using System.Drawing.Imaging;

namespace CommShare;

internal static partial class PopupChecks
{
    // Exercise a real layered child, without taking over Explorer's network slot.
    private static void CheckIndicator(string directory)
    {
        Directory.CreateDirectory(directory);
        // DoEvents without an Application.Run loop can remove the context
        // before an async layout result returns to the UI thread.
        using var ui = new WindowsFormsSynchronizationContext();
        var work = Screen.PrimaryScreen!.WorkingArea;
        using var bar = new Form
        {
            FormBorderStyle = FormBorderStyle.None, StartPosition = FormStartPosition.Manual,
            ShowInTaskbar = false, TopMost = true, BackColor = Color.FromArgb(28, 28, 28),
            ClientSize = new Size(96, 64), Location = new Point(work.Left + 120, work.Top + 100)
        };
        var native = new Rectangle(32, 16, 32, 32);
        bar.Paint += (_, e) => e.Graphics.FillEllipse(Brushes.Magenta, Rectangle.Inflate(native, 0, -4));
        SetWindowLong(bar.Handle, -20, GetWindowLong(bar.Handle, -20) | 0x08000000);
        bar.Show();
        Pump(120);
        SynchronizationContext.SetSynchronizationContext(ui);
        var slot = bar.RectangleToScreen(native);
        var expected = ShellIndicator.IconBounds(slot);
        var center = new Point(slot.Left + slot.Width / 2, slot.Top + slot.Height / 2);
        var target = WindowFromPoint(center);
        int reads = 0;
        using var indicator = new ShellIndicator(() => bar.Handle, () =>
        {
            // Simulate an Explorer accessibility query taking longer than the hover animation.
            if (Interlocked.Increment(ref reads) > 1) Thread.Sleep(650);
            return slot;
        });
        var phone = new SignalFrame(4, null, "phone", false, Traffic.Download);
        indicator.UpdateSignal(phone);
        for (int i = 0; i < 30 && !indicator.Visible; i++) Pump(20);
        if (!indicator.Visible || indicator.Bounds != expected || expected.Width != 44 || expected.Height != 32)
            throw new Exception($"Invalid network bounds: {indicator.Bounds}, expected {expected}.");

        void Check(int level, string name)
        {
            bar.BackColor = Color.FromArgb(level, level, level);
            bar.Refresh();
            Pump(145);
            using var capture = new Bitmap(bar.ClientSize.Width, bar.ClientSize.Height);
            using (var graphics = Graphics.FromImage(capture))
                graphics.CopyFromScreen(bar.PointToScreen(Point.Empty), Point.Empty, bar.ClientSize);
            capture.Save(Path.Combine(directory, name + ".png"), ImageFormat.Png);
            int stale = 0, oldGlyph = 0, signal = 0;
            for (int y = native.Top; y < native.Bottom; y++)
            for (int x = native.X - 6; x < native.Right + 6; x++)
            {
                var c = capture.GetPixel(x, y);
                if (level < 128 ? c.R < level - 2 : c.R > level + 2) stale++;
                if (c.R - c.G > 20 || c.B - c.G > 20) oldGlyph++;
                if (Math.Abs(c.R - level) > 100) signal++;
            }
            Console.WriteLine($"{name} stale={stale}, underlying={oldGlyph}, signal={signal}");
            int surface = capture.GetPixel(native.Left + native.Width / 2, native.Top + 3).R;
            if (stale != 0 || oldGlyph != 0 || signal < 150 || Math.Abs(surface - level) > 2 ||
                WindowFromPoint(center) != target)
                throw new Exception($"Stale background, missing glyph or changed hit target at {name}.");
        }
        Check(28, "idle");
        Check(43, "hover");
        Check(236, "light");
        Check(28, "restored");
        indicator.UpdateSignal(phone with { Network = "wifi" });
        Present();
        if (indicator.Visible || WindowFromPoint(center) != target)
            throw new Exception("Wi-Fi did not restore the native button.");
    }
}
