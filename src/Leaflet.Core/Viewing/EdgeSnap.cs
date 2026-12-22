namespace Leaflet.Core.Viewing;

/// <summary>
/// Moves the edges of a selection to where the colours of the pages change nearby: a panel's border, the end of a
/// margin. An edge is moved only along a straight change that runs along much of it and stands out from what is
/// around it, so it is not caught by the texture of a drawing. The edges of the pages count as well.
/// </summary>
/// <param name="placements">Where the pages are drawn (SpreadLayout).</param>
/// <param name="pageSizes">Pixel sizes of the pages by slot; zero for a page that failed to load.</param>
/// <param name="read">
/// Reads a part of a page as 4 bytes a pixel (the first 3 are the colour), row by row without gaps; null when it cannot.
/// </param>
/// <param name="range">How far an edge is moved at most, in the same pixels as the placements.</param>
public sealed class EdgeSnap(
    IReadOnlyList<PagePlacement> placements,
    IReadOnlyList<(int Width, int Height)> pageSizes,
    Func<int, PixelRect, byte[]?> read,
    double range)
{
    /// <summary>The least score (0 to 1) of a change to snap to: a full change along a fifth of the edge, or a faint one along all of it.</summary>
    private const double MinScore = 0.2;

    /// <summary>How much a change must stand out from the average around it.</summary>
    private const double MinProminence = 1.6;

    /// <summary>The score of a page's own edge.</summary>
    private const double PageEdgeScore = 0.5;

    /// <summary>Differences up to this (of 255) are noise, as from JPEG.</summary>
    private const int Noise = 6;

    /// <summary>The changes are compared with at least this many page pixels to each side.</summary>
    private const int MinContext = 8;

    /// <summary>At most about this many pixels along the edge are looked at.</summary>
    private const int MaxSamples = 512;

    /// <summary>Two edges are not brought nearer to each other than this.</summary>
    private const double MinSize = 2;

    private readonly ViewRect _bounds = SpreadCrop.Bounds(placements);

    /// <summary>
    /// <see cref="SpreadCrop.FromCorners"/> with the edges snapped. With a ratio, only the one of the two moving
    /// edges that is nearer to a change is on it; the other follows from the shape.
    /// </summary>
    /// <param name="snapAnchor">Whether the edges at the fixed corner snap too (a new selection).</param>
    public ViewRect FromCorners(double anchorX, double anchorY, double x, double y, bool snapAnchor, double? ratio = null)
    {
        var raw = SpreadCrop.FromCorners(anchorX, anchorY, x, y, _bounds, ratio);
        if (raw.IsEmpty) return raw;
        var (toRight, toBottom) = (x >= anchorX, y >= anchorY);
        var (fixedX, movingX) = toRight ? (raw.X, raw.Right) : (raw.Right, raw.X);
        var (fixedY, movingY) = toBottom ? (raw.Y, raw.Bottom) : (raw.Bottom, raw.Y);

        if (snapAnchor)
        {
            fixedX = Apart(SnapX(fixedX, raw.Y, raw.Bottom), fixedX, movingX);
            fixedY = Apart(SnapY(fixedY, raw.X, raw.Right), fixedY, movingY);
        }
        var snappedX = Apart(SnapX(movingX, raw.Y, raw.Bottom), movingX, fixedX);
        var snappedY = Apart(SnapY(movingY, raw.X, raw.Right), movingY, fixedY);
        if (ratio is not { } shape || shape <= 0)
        {
            return SpreadCrop.FromCorners(fixedX, fixedY, snappedX, snappedY, _bounds);
        }

        var (movedX, movedY) = (Math.Abs(snappedX - movingX), Math.Abs(snappedY - movingY));
        if (movedX > 0 && (movedY == 0 || movedX <= movedY))
        {
            var height = Math.Abs(snappedX - fixedX) / shape;
            return SpreadCrop.FromCorners(fixedX, fixedY, snappedX, toBottom ? fixedY + height : fixedY - height, _bounds, shape);
        }
        if (movedY > 0)
        {
            var width = Math.Abs(snappedY - fixedY) * shape;
            return SpreadCrop.FromCorners(fixedX, fixedY, toRight ? fixedX + width : fixedX - width, snappedY, _bounds, shape);
        }
        return SpreadCrop.FromCorners(fixedX, fixedY, movingX, movingY, _bounds, shape);
    }

    /// <summary>The rectangle moved so that its left or right, and its top or bottom, whichever is nearer, is on a change. Keeps its size.</summary>
    public ViewRect Move(ViewRect rect)
    {
        var dx = Nearer(SnapX(rect.X, rect.Y, rect.Bottom) - rect.X, SnapX(rect.Right, rect.Y, rect.Bottom) - rect.Right);
        var dy = Nearer(SnapY(rect.Y, rect.X, rect.Right) - rect.Y, SnapY(rect.Bottom, rect.X, rect.Right) - rect.Bottom);
        return SpreadCrop.Move(rect, dx, dy, _bounds);
    }

    /// <summary>A left or right edge at <paramref name="x"/> moved while the opposite edge stays.</summary>
    public double EdgeX(double x, double opposite, double top, double bottom) => Apart(SnapX(x, top, bottom), x, opposite);

    /// <summary>A top or bottom edge at <paramref name="y"/> moved while the opposite edge stays.</summary>
    public double EdgeY(double y, double opposite, double left, double right) => Apart(SnapY(y, left, right), y, opposite);

    private static double Nearer(double? a, double? b) =>
        a is not { } first ? b ?? 0 : b is not { } second || Math.Abs(first) <= Math.Abs(second) ? first : second;

    /// <summary>The snapped edge, or the edge as it was when snapping would bring it onto the opposite edge or past it.</summary>
    private static double Apart(double? snapped, double position, double opposite) =>
        snapped is { } s && (s - opposite) * Math.Sign(position - opposite) >= MinSize ? s : position;

    private double? SnapX(double x, double top, double bottom) => Snap(x, top, bottom, vertical: true);

    private double? SnapY(double y, double left, double right) => Snap(y, left, right, vertical: false);

    /// <summary>Where the edge at <paramref name="position"/>, running from..to, goes; null when nothing is near.</summary>
    private double? Snap(double position, double from, double to, bool vertical)
    {
        // A short edge finds a "straight change" in anything.
        if (to - from < range * 2) return null;
        // Dragged to the end of the pages or past it: all of the page is wanted.
        var (first, last) = vertical ? (_bounds.X, _bounds.Right) : (_bounds.Y, _bounds.Bottom);
        if (position <= first + 0.5 || position >= last - 0.5) return null;

        double? best = null;
        var bestScore = 0.0;
        foreach (var page in placements)
        {
            if (page.Scale <= 0 || page.Slot >= pageSizes.Count) continue;
            var (width, height) = pageSizes[page.Slot];
            // Across: the axis the edge moves on. Along: the axis it runs on.
            var (across, along) = vertical ? (width, height) : (height, width);
            var (originAcross, originAlong) = vertical ? (page.X, page.Y) : (page.Y, page.X);
            var start = Math.Clamp((int)Math.Round((from - originAlong) / page.Scale), 0, along);
            var end = Math.Clamp((int)Math.Round((to - originAlong) / page.Scale), 0, along);
            var center = (position - originAcross) / page.Scale;
            var reach = range / page.Scale;
            var low = (int)Math.Max(0, Math.Ceiling(center - reach));
            var high = (int)Math.Min(across, Math.Floor(center + reach));
            if (end <= start || low > high) continue;

            // Across a spread, a page counts by how much of the edge is on it.
            var share = Math.Min(1, (end - start) * page.Scale / (to - from));
            void Offer(int line, double score)
            {
                var weighted = score * share * (1 - 0.5 * Math.Abs(line - center) / reach);
                if (weighted <= bestScore) return;
                (best, bestScore) = (originAcross + line * page.Scale, weighted);
            }
            if (low == 0) Offer(0, PageEdgeScore);
            if (high == across) Offer(across, PageEdgeScore);

            var around = (int)Math.Ceiling(Math.Max(reach, MinContext));
            var stripStart = Math.Max(0, (int)Math.Floor(center) - around);
            var stripEnd = Math.Min(across, (int)Math.Ceiling(center) + around);
            if (stripEnd - stripStart < 2) continue;
            var strip = vertical
                ? new PixelRect(stripStart, start, stripEnd - stripStart, end - start)
                : new PixelRect(start, stripStart, end - start, stripEnd - stripStart);
            if (read(page.Slot, strip) is not { } pixels) continue;

            var scores = Scores(pixels, strip.Width, strip.Height, vertical);
            var needed = Math.Max(MinScore, scores.Average() * MinProminence);
            for (var i = 0; i < scores.Length; i++)
            {
                var line = stripStart + i + 1;
                if (line < low || line > high || scores[i] < needed) continue;
                // The middle of a blurred change, not its side that is nearer to the mouse.
                if ((i > 0 && scores[i - 1] > scores[i]) || (i + 1 < scores.Length && scores[i + 1] > scores[i])) continue;
                Offer(line, scores[i]);
            }
        }
        return best;
    }

    /// <summary>
    /// How much the colour changes (0 to 1) between each two neighbouring columns (or rows), averaged along them.
    /// The square root counts a faint change all along for more than a strong one in a few places.
    /// </summary>
    private static double[] Scores(byte[] pixels, int width, int height, bool vertical)
    {
        var (across, along) = vertical ? (width, height) : (height, width);
        var (stepAcross, stepAlong) = vertical ? (4, width * 4) : (width * 4, 4);
        var skip = Math.Max(1, along / MaxSamples);
        var scores = new double[across - 1];
        var samples = 0;
        for (var a = 0; a < along; a += skip, samples++)
        {
            var at = a * stepAlong;
            for (var i = 0; i < scores.Length; i++, at += stepAcross)
            {
                var next = at + stepAcross;
                var difference = Math.Max(Math.Abs(pixels[at] - pixels[next]),
                    Math.Max(Math.Abs(pixels[at + 1] - pixels[next + 1]), Math.Abs(pixels[at + 2] - pixels[next + 2])));
                if (difference > Noise) scores[i] += Roots[difference];
            }
        }
        for (var i = 0; i < scores.Length; i++) scores[i] /= samples;
        return scores;
    }

    private static readonly double[] Roots = [.. Enumerable.Range(0, 256).Select(d => Math.Sqrt(d / 255.0))];
}
