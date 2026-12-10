namespace Leaflet.Core.Viewing;

/// <summary>A rectangle in screen pixels (or in the pixels of the picture cut out).</summary>
public readonly record struct ViewRect(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;

    public double Bottom => Y + Height;

    public bool IsEmpty => Width <= 0 || Height <= 0;

    public static ViewRect FromEdges(double left, double top, double right, double bottom) =>
        new(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));

    public ViewRect Intersect(ViewRect other) => FromEdges(
        Math.Max(X, other.X), Math.Max(Y, other.Y), Math.Min(Right, other.Right), Math.Min(Bottom, other.Bottom));
}

/// <summary>A rectangle in the pixels of a page.</summary>
public readonly record struct PixelRect(int X, int Y, int Width, int Height);

/// <summary>The part of one page that goes into the picture cut out, and where it goes in it.</summary>
/// <param name="Slot">The page in the spread in reading order, as in <see cref="PagePlacement.Slot"/>.</param>
/// <param name="Target">Where the part goes, in the pixels of the picture cut out.</param>
public sealed record CropPart(int Slot, PixelRect Source, ViewRect Target);

/// <summary>How to cut a picture out of a spread: its size and the parts of the pages in it.</summary>
public sealed record CropPlan(int Width, int Height, IReadOnlyList<CropPart> Parts);

/// <summary>
/// Cutting out a rectangle selected on the screen (the image view's selection): from one page at the page's own
/// pixels, or across the two pages of a spread joined side by side.
/// </summary>
public static class SpreadCrop
{
    /// <summary>The thumbnails' shape (width : height): what Shift keeps a selection to.</summary>
    public const double TitleRatio = 3.0 / 4.0;

    /// <summary>The rectangle the pages are drawn in, around all of them.</summary>
    public static ViewRect Bounds(IReadOnlyList<PagePlacement> placements)
    {
        if (placements.Count == 0) return default;
        return ViewRect.FromEdges(
            placements.Min(p => p.X), placements.Min(p => p.Y),
            placements.Max(p => p.X + p.Width), placements.Max(p => p.Y + p.Height));
    }

    /// <summary>
    /// The picture the selection cuts out, or null when it holds no whole pixel of a page.
    /// One page is cut at its own pixels. Across two pages the parts keep the finer page's pixels, and a gap
    /// beside the shorter page (when the heights are not equal) stays as background.
    /// </summary>
    /// <param name="placements">Where the pages are drawn (SpreadLayout).</param>
    /// <param name="pageSizes">Pixel sizes of the pages by slot.</param>
    /// <param name="selection">The selection in the same pixels as the placements.</param>
    public static CropPlan? Plan(IReadOnlyList<PagePlacement> placements, IReadOnlyList<(int Width, int Height)> pageSizes, ViewRect selection)
    {
        var parts = new List<(PagePlacement Page, PixelRect Source)>();
        foreach (var page in placements.OrderBy(p => p.X))
        {
            if (page.Scale <= 0 || page.Slot >= pageSizes.Count) continue;
            var drawn = new ViewRect(page.X, page.Y, page.Width, page.Height).Intersect(selection);
            if (drawn.IsEmpty) continue;
            var (width, height) = pageSizes[page.Slot];
            var left = Math.Clamp((int)Math.Round((drawn.X - page.X) / page.Scale), 0, width);
            var top = Math.Clamp((int)Math.Round((drawn.Y - page.Y) / page.Scale), 0, height);
            var right = Math.Clamp((int)Math.Round((drawn.Right - page.X) / page.Scale), 0, width);
            var bottom = Math.Clamp((int)Math.Round((drawn.Bottom - page.Y) / page.Scale), 0, height);
            if (right <= left || bottom <= top) continue;
            parts.Add((page, new PixelRect(left, top, right - left, bottom - top)));
        }
        if (parts.Count == 0) return null;
        if (parts.Count == 1)
        {
            var (page, source) = parts[0];
            return new CropPlan(source.Width, source.Height, [new CropPart(page.Slot, source, new ViewRect(0, 0, source.Width, source.Height))]);
        }

        // The parts as drawn, around all of them, enlarged to the finer page's pixels.
        var drawnParts = parts.Select(p => (p.Page, p.Source, Drawn: new ViewRect(
            p.Page.X + p.Source.X * p.Page.Scale, p.Page.Y + p.Source.Y * p.Page.Scale,
            p.Source.Width * p.Page.Scale, p.Source.Height * p.Page.Scale))).ToList();
        var around = ViewRect.FromEdges(
            drawnParts.Min(p => p.Drawn.X), drawnParts.Min(p => p.Drawn.Y),
            drawnParts.Max(p => p.Drawn.Right), drawnParts.Max(p => p.Drawn.Bottom));
        var factor = drawnParts.Max(p => 1 / p.Page.Scale);
        var result = drawnParts.Select(p => new CropPart(p.Page.Slot, p.Source, new ViewRect(
            (p.Drawn.X - around.X) * factor, (p.Drawn.Y - around.Y) * factor, p.Drawn.Width * factor, p.Drawn.Height * factor))).ToList();
        return new CropPlan(
            Math.Max(1, (int)Math.Round(around.Width * factor)),
            Math.Max(1, (int)Math.Round(around.Height * factor)),
            result);
    }

    /// <summary>
    /// The rectangle between a fixed corner and the mouse, kept inside <paramref name="bounds"/>. With
    /// <paramref name="ratio"/> (width : height) it keeps that shape, as large as the mouse allows.
    /// </summary>
    public static ViewRect FromCorners(double anchorX, double anchorY, double x, double y, ViewRect bounds, double? ratio = null)
    {
        anchorX = Math.Clamp(anchorX, bounds.X, bounds.Right);
        anchorY = Math.Clamp(anchorY, bounds.Y, bounds.Bottom);
        x = Math.Clamp(x, bounds.X, bounds.Right);
        y = Math.Clamp(y, bounds.Y, bounds.Bottom);
        if (ratio is not { } shape || shape <= 0)
        {
            return ViewRect.FromEdges(Math.Min(anchorX, x), Math.Min(anchorY, y), Math.Max(anchorX, x), Math.Max(anchorY, y));
        }
        var width = Math.Abs(x - anchorX);
        var height = Math.Abs(y - anchorY);
        // The larger of the two sizes the mouse asks for, then made smaller if it leaves the bounds.
        if (width > height * shape) height = width / shape;
        else width = height * shape;
        var right = x >= anchorX;
        var down = y >= anchorY;
        var roomX = right ? bounds.Right - anchorX : anchorX - bounds.X;
        var roomY = down ? bounds.Bottom - anchorY : anchorY - bounds.Y;
        if (width > roomX)
        {
            width = roomX;
            height = width / shape;
        }
        if (height > roomY)
        {
            height = roomY;
            width = height * shape;
        }
        var left = right ? anchorX : anchorX - width;
        var top = down ? anchorY : anchorY - height;
        return new ViewRect(left, top, width, height);
    }

    /// <summary>The rectangle moved by (dx, dy), kept inside <paramref name="bounds"/> without changing its size.</summary>
    public static ViewRect Move(ViewRect rect, double dx, double dy, ViewRect bounds)
    {
        var x = Math.Clamp(rect.X + dx, bounds.X, Math.Max(bounds.X, bounds.Right - rect.Width));
        var y = Math.Clamp(rect.Y + dy, bounds.Y, Math.Max(bounds.Y, bounds.Bottom - rect.Height));
        return rect with { X = x, Y = y };
    }
}

/// <summary>
/// The pages zoomed in over their layout (while a selection is made), and moved so the point under the mouse stays
/// under it. <see cref="Zoom"/> 1 is the layout as it is.
/// </summary>
public readonly record struct ViewZoom(double Zoom, double PanX, double PanY)
{
    public static ViewZoom None => new(1, 0, 0);

    /// <summary>Zoomed to <paramref name="zoom"/> around (x, y), the point under the mouse in the view.</summary>
    public ViewZoom At(double zoom, double x, double y) => zoom == 1
        ? None
        : new(zoom, x - (x - PanX) * (zoom / Zoom), y - (y - PanY) * (zoom / Zoom));

    /// <summary>
    /// The placements zoomed and moved, and the move kept so that the pages stay on screen: larger than the view
    /// they cover it, smaller they are centred.
    /// </summary>
    public (IReadOnlyList<PagePlacement> Placements, ViewZoom Kept) Apply(IReadOnlyList<PagePlacement> placements, double viewWidth, double viewHeight)
    {
        if (Zoom == 1 || placements.Count == 0) return (placements, None);
        var bounds = SpreadCrop.Bounds(placements);
        var kept = new ViewZoom(Zoom,
            Keep(PanX, bounds.X * Zoom, bounds.Width * Zoom, viewWidth),
            Keep(PanY, bounds.Y * Zoom, bounds.Height * Zoom, viewHeight));
        var zoom = Zoom;
        var zoomed = placements.Select(p => p with
        {
            X = p.X * zoom + kept.PanX,
            Y = p.Y * zoom + kept.PanY,
            Width = p.Width * zoom,
            Height = p.Height * zoom,
            Scale = p.Scale * zoom,
        }).ToList();
        return (zoomed, kept);
    }

    /// <summary>The move along one axis for pages starting at start (zoomed) and this long, in a view this long.</summary>
    private static double Keep(double pan, double start, double length, double view) =>
        length <= view ? (view - length) / 2 - start : Math.Clamp(pan, view - (start + length), -start);
}
