using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace CommShare.Desktop;

// Both pages are measured at their final width. Reveal the body from the
// top and pin the action row to the bottom, without resampling any text.
internal sealed class PopupResizeSurface : Control
{
    private Bitmap? previous, current;
    private int footer;
    private float progress;
    internal int StartHeight => previous?.Height ?? 0;
    internal bool Running => previous != null;

    internal PopupResizeSurface()
    {
        Visible = TabStop = false;
        Dock = DockStyle.Fill;
        SetStyle(ControlStyles.Opaque | ControlStyles.ResizeRedraw | ControlStyles.OptimizedDoubleBuffer, true);
    }

    private static Bitmap Snapshot(Control page)
    {
        var image = new Bitmap(page.Width, page.Height, PixelFormat.Format32bppRgb);
        try { page.DrawToBitmap(image, page.ClientRectangle); }
        catch { image.Dispose(); throw; }
        return image;
    }

    internal void Remember(Control page)
    {
        current?.Dispose();
        current = Snapshot(page);
    }

    internal bool Begin(Control page, int actionsHeight)
    {
        if (current == null || current.Width != page.Width || page.Height <= actionsHeight) return false;
        if (Running)
        {
            // A second command can reverse an unfinished transition.
            var visible = Snapshot(this);
            previous?.Dispose();
            current.Dispose();
            previous = visible;
        }
        else previous = current;
        current = Snapshot(page);
        footer = actionsHeight;
        progress = 0;
        BackColor = page.BackColor;
        BringToFront();
        Show();
        Refresh();
        return true;
    }

    internal void Advance(float amount)
    {
        progress = amount;
        Refresh();
    }

    internal void Finish(bool clear = false)
    {
        Hide();
        SendToBack();
        previous?.Dispose();
        previous = null;
        if (clear) { current?.Dispose(); current = null; }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        if (previous == null || current == null) return;
        int body = Math.Max(0, Height - footer);
        int shared = Math.Min(current.Height, previous.Height) - footer;
        int clip = Math.Min(body, shared);
        if (clip > 0)
            g.DrawImageUnscaledAndClipped(current, new Rectangle(0, 0, Width, clip));
        if (body > shared)
        {
            bool expanding = current.Height > previous.Height;
            var taller = expanding ? current : previous;
            int extra = body - shared;
            float amount = expanding ? progress : 1 - progress;
            using var fade = new ImageAttributes();
            fade.SetColorMatrix(new ColorMatrix { Matrix33 = Math.Min(1, amount * 1.6f) });
            g.DrawImage(taller, new Rectangle(0, shared, Width, extra), 0, shared, Width, extra, GraphicsUnit.Pixel, fade);
            int depth = Math.Min(extra, LogicalToDeviceUnits(12));
            var edge = new Rectangle(0, body - depth, Width, depth);
            using var veil = new LinearGradientBrush(edge, Color.FromArgb(0, BackColor),
                Color.FromArgb((int)(255 * Math.Min(1, (1 - amount) * 5)), BackColor), LinearGradientMode.Vertical);
            g.FillRectangle(veil, edge);
        }
        g.DrawImage(current, new Rectangle(0, body, Width, footer), 0, current.Height - footer, Width, footer, GraphicsUnit.Pixel);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { previous?.Dispose(); current?.Dispose(); }
        base.Dispose(disposing);
    }
}
