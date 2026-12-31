using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace CommShare.Mac.App;

// Two independent devices. The dotted radio path becomes solid only after
// verification. No phone signal quality or cellular technology is inferred.
internal sealed class LinkArt(bool dark, bool online, bool trouble) : Control
{
    public override void Render(DrawingContext ctx)
    {
        base.Render(ctx);
        IBrush ink = Brush.Parse(dark ? "#8BB6FF" : "#195DCE");
        IBrush paper = Brush.Parse(dark ? "#203656" : "#FFFFFF");
        IBrush tint = Brush.Parse(dark ? "#254980" : "#D3E5FF");
        IBrush halo = Brush.Parse(dark ? "#213F66" : "#DEEBFF");
        IBrush active = Brush.Parse(online ? (dark ? "#50DDB6" : "#008C70") : trouble ? "#CC7714" : dark ? "#6FA8FF" : "#4F92FB");
        void Line(IBrush color, double w, double x, double y, double endX, double endY)
            => ctx.DrawLine(new Pen(color, w, lineCap: PenLineCap.Round), new(x, y), new(endX, endY));
        void Box(IBrush brush, double x, double y, double width, double height, double r, IPen? outline = null)
            => ctx.DrawRectangle(brush, outline, new Rect(x, y, width, height), r, r);
        void Dot(IBrush brush, double x, double y, double r) => ctx.DrawEllipse(brush, null, new Point(x, y), r, r);
        var outline = new Pen(ink, 2.5);
        Dot(halo, 115, 65, 61);
        Dot(tint, 89, 69, 43);
        Dot(tint, 179, 48, 30);
        ctx.DrawEllipse(tint, null, new Point(113, 111), 93, 6);
        Box(paper, 20, 41, 94, 63, 7, outline);
        Box(halo, 26, 47, 82, 50, 4);
        Box(paper, 12, 102, 110, 8, 4, outline);
        Line(ink, 2, 60, 102, 74, 102);
        Box(paper, 164, 21, 44, 89, 10, outline);
        Box(halo, 169, 26, 34, 78, 6);
        Line(ink, 3, 182, 28, 190, 28);
        Line(ink, 2, 180, 104, 192, 104);
        for (int i = 0; i < 3; i++)
            Line(active, 4, 178 + i * 8, 75, 178 + i * 8, 69 - i * 6);
        if (online)
            Line(active, 3, 114, 69, 165, 69);
        else
            for (int i = 0; i < 5; i++)
                Dot(active, 120 + i * 10, 69, 2.1);
        Dot(paper, 67, 72, 17);
        if (online)
        {
            Line(active, 3.5, 59, 72, 65, 77);
            Line(active, 3.5, 65, 77, 76, 66);
        }
        else
        {
            ctx.DrawGeometry(null, new Pen(active, 2.7, lineCap: PenLineCap.Round),
                StreamGeometry.Parse("M 57,68 Q 67,59 77,68 M 61,73 Q 67,68 73,73"));
            Dot(active, 67, 78, 2.1);
        }
    }
}
