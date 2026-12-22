using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Leaflet.Core.Viewing;

namespace Leaflet.App.Controls;

// ---- The selection: a rectangle dragged with the left button, as in a paint program ----------
//
// Dragging on the pages selects a rectangle; it can then be moved (drag inside) and resized (the corners and
// the edges). Shift keeps the corners to the shape of the thumbnails (3:4). A click without a drag, another
// page or another layout ends it. The selection may cross both pages of a spread. It is kept relative to the
// pages on screen, so it stays on the same part of the pages when the window is resized.
//
// The edges snap to where the colours change nearby (EdgeSnap: a panel's border, the end of a margin); not while
// Ctrl is down.
//
// While there is a selection, the wheel zooms in and out around the mouse (instead of turning pages), to set
// the selection finely; the selection is zoomed with the pages, and dragging with the middle button moves the
// zoomed pages. Ending the selection shows the pages as before.
public sealed partial class SpreadView
{
    /// <summary>How much one notch of the wheel zooms.</summary>
    private const double ZoomStep = 1.25;

    /// <summary>The most the pages are zoomed in, over their normal size on screen.</summary>
    private const double MaxZoom = 32;

    /// <summary>The zoom over the normal layout, and where the zoomed pages are moved to.</summary>
    private ViewZoom _zoom = ViewZoom.None;

    /// <summary>How near (in DIPs) a corner or an edge must be to grab it.</summary>
    private const double Grip = 6;

    /// <summary>A drag shorter than this (in DIPs) is a click: it ends the selection.</summary>
    private const double ClickDistance = 4;

    /// <summary>How far (in DIPs) an edge snaps to a change of colour.</summary>
    private const double SnapDistance = 8;

    private IReadOnlyList<PagePlacement> _placements = [];
    private DpiScale _dpi = new(1, 1);

    /// <summary>The selection as fractions of <see cref="PagesBounds"/>, or null.</summary>
    private ViewRect? _selection;

    private Drag _drag;

    /// <summary>The selection changed (made, moved, resized or ended).</summary>
    public event EventHandler? SelectionChanged;

    public bool HasSelection => _selection is not null;

    public void ClearSelection()
    {
        _drag = default;
        if (IsMouseCaptured) ReleaseMouseCapture();
        if (_selection is null) return;
        _selection = null;
        _zoom = ViewZoom.None;
        InvalidateVisual();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>How to cut out the selection from the pages shown, or null when there is nothing to cut.</summary>
    public CropPlan? SelectionPlan()
    {
        if (SelectionOnScreen() is not { } selection) return null;
        var sizes = _pages.Select(p => (p.PixelWidth, p.PixelHeight)).ToList();
        return SpreadCrop.Plan(_placements, sizes, selection);
    }

    /// <summary>The rectangle around the pages, in screen pixels.</summary>
    private ViewRect PagesBounds => SpreadCrop.Bounds(_placements);

    /// <summary>The selection in screen pixels (like the placements).</summary>
    private ViewRect? SelectionOnScreen()
    {
        if (_selection is not { } s) return null;
        var bounds = PagesBounds;
        if (bounds.IsEmpty) return null;
        return new ViewRect(bounds.X + s.X * bounds.Width, bounds.Y + s.Y * bounds.Height, s.Width * bounds.Width, s.Height * bounds.Height);
    }

    private void SetSelectionOnScreen(ViewRect rect)
    {
        var bounds = PagesBounds;
        if (bounds.IsEmpty) return;
        _selection = new ViewRect((rect.X - bounds.X) / bounds.Width, (rect.Y - bounds.Y) / bounds.Height,
            rect.Width / bounds.Width, rect.Height / bounds.Height);
        InvalidateVisual();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    private Point ToScreenPixels(Point dip) => new(dip.X * _dpi.DpiScaleX, dip.Y * _dpi.DpiScaleY);

    // ---- Mouse ---------------------------------------------------------------------------

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Focus();
        if (_placements.Count == 0 || e.ClickCount > 1 || _drag.Kind == DragKind.Pan) return;
        var point = ToScreenPixels(e.GetPosition(this));
        var grab = HitTest(point);
        var current = SelectionOnScreen();
        _drag = grab switch
        {
            Edges.None or Edges.Outside => new Drag(DragKind.Create, point, Edges.Right | Edges.Bottom, new ViewRect(point.X, point.Y, 0, 0)),
            Edges.Inside => new Drag(DragKind.Move, point, Edges.None, current!.Value),
            _ => new Drag(DragKind.Resize, point, grab, current!.Value),
        };
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var point = ToScreenPixels(e.GetPosition(this));
        if (_drag.Kind == DragKind.Pan && IsMouseCaptured)
        {
            // The pages follow the mouse; the view keeps them on screen when drawn (ViewZoom.Apply).
            _zoom = _zoom with { PanX = _drag.StartRect.X + point.X - _drag.StartPoint.X, PanY = _drag.StartRect.Y + point.Y - _drag.StartPoint.Y };
            InvalidateVisual();
            return;
        }
        if (_drag.Kind == DragKind.None || !IsMouseCaptured)
        {
            Cursor = CursorFor(_placements.Count == 0 ? Edges.Outside : HitTest(point));
            return;
        }
        DragTo(point);
    }

    /// <summary>The selection as the drag makes it with the mouse at the point and the keys (Shift, Ctrl) down now.</summary>
    private void DragTo(Point point)
    {
        var bounds = PagesBounds;
        var snap = Keyboard.Modifiers.HasFlag(ModifierKeys.Control) ? null : Snapping();
        var shape = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? SpreadCrop.TitleRatio : (double?)null;
        var start = _drag.StartRect;
        ViewRect rect;
        switch (_drag.Kind)
        {
            case DragKind.Create:
                if (_selection is null && Distance(point, _drag.StartPoint) < ClickDistance * _dpi.DpiScaleX) return;
                rect = snap?.FromCorners(_drag.StartPoint.X, _drag.StartPoint.Y, point.X, point.Y, snapAnchor: true, shape)
                    ?? SpreadCrop.FromCorners(_drag.StartPoint.X, _drag.StartPoint.Y, point.X, point.Y, bounds, shape);
                break;
            case DragKind.Move:
                rect = SpreadCrop.Move(start, point.X - _drag.StartPoint.X, point.Y - _drag.StartPoint.Y, bounds);
                if (snap is not null) rect = snap.Move(rect);
                break;
            default:
                var edges = _drag.Edges;
                var isCorner = (edges & (Edges.Left | Edges.Right)) != 0 && (edges & (Edges.Top | Edges.Bottom)) != 0;
                if (isCorner)
                {
                    // The opposite corner stays.
                    var anchorX = edges.HasFlag(Edges.Left) ? start.Right : start.X;
                    var anchorY = edges.HasFlag(Edges.Top) ? start.Bottom : start.Y;
                    rect = snap?.FromCorners(anchorX, anchorY, point.X, point.Y, snapAnchor: false, shape)
                        ?? SpreadCrop.FromCorners(anchorX, anchorY, point.X, point.Y, bounds, shape);
                }
                else
                {
                    var x = Math.Clamp(point.X, bounds.X, bounds.Right);
                    var y = Math.Clamp(point.Y, bounds.Y, bounds.Bottom);
                    if (snap is not null)
                    {
                        if ((edges & (Edges.Left | Edges.Right)) != 0) x = snap.EdgeX(x, edges.HasFlag(Edges.Left) ? start.Right : start.X, start.Y, start.Bottom);
                        else y = snap.EdgeY(y, edges.HasFlag(Edges.Top) ? start.Bottom : start.Y, start.X, start.Right);
                    }
                    var left = edges.HasFlag(Edges.Left) ? x : start.X;
                    var right = edges.HasFlag(Edges.Right) ? x : start.Right;
                    var top = edges.HasFlag(Edges.Top) ? y : start.Y;
                    var bottom = edges.HasFlag(Edges.Bottom) ? y : start.Bottom;
                    rect = ViewRect.FromEdges(Math.Min(left, right), Math.Min(top, bottom), Math.Max(left, right), Math.Max(top, bottom));
                }
                break;
        }
        SetSelectionOnScreen(rect);
    }

    /// <summary>Snapping on the pages as they are shown now.</summary>
    private EdgeSnap Snapping() => new(
        _placements, [.. _pages.Select(p => (p.PixelWidth, p.PixelHeight))], ReadPixels, SnapDistance * _dpi.DpiScaleX);

    /// <summary>A part of a page as Pbgra32 (what is see-through is dark, like the view's background), or null.</summary>
    private byte[]? ReadPixels(int slot, PixelRect part)
    {
        if (_pages[slot].Bitmap is not { } bitmap) return null;
        try
        {
            // Only the part is copied and converted: a whole page can be 100 MB.
            BitmapSource source = new CroppedBitmap(bitmap, new Int32Rect(part.X, part.Y, part.Width, part.Height));
            if (source.Format != PixelFormats.Pbgra32) source = new FormatConvertedBitmap(source, PixelFormats.Pbgra32, null, 0);
            var pixels = new byte[part.Width * part.Height * 4];
            source.CopyPixels(pixels, part.Width * 4, 0);
            return pixels;
        }
        catch (Exception)
        {
            // Without its pixels the page only has nothing to snap to.
            return null;
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!e.IsRepeat) ModifierChanged(e.Key);
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        ModifierChanged(e.Key);
    }

    /// <summary>Ctrl or Shift pressed or released during a drag counts at once, not when the mouse moves next.</summary>
    private void ModifierChanged(Key key)
    {
        if (key is not (Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift)) return;
        if (_drag.Kind is DragKind.None or DragKind.Pan || !IsMouseCaptured) return;
        DragTo(ToScreenPixels(Mouse.GetPosition(this)));
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        // The middle button moves the zoomed pages (there is nothing to move otherwise).
        if (e.ChangedButton != MouseButton.Middle || _zoom.Zoom == 1 || _drag.Kind != DragKind.None) return;
        Focus();
        var point = ToScreenPixels(e.GetPosition(this));
        _drag = new Drag(DragKind.Pan, point, Edges.None, new ViewRect(_zoom.PanX, _zoom.PanY, 0, 0));
        CaptureMouse();
        Cursor = Cursors.ScrollAll;
        e.Handled = true;
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.ChangedButton != MouseButton.Middle || _drag.Kind != DragKind.Pan) return;
        _drag = default;
        ReleaseMouseCapture();
        Cursor = CursorFor(HitTest(ToScreenPixels(e.GetPosition(this))));
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_drag.Kind is DragKind.None or DragKind.Pan) return;
        var drag = _drag;
        _drag = default;
        ReleaseMouseCapture();
        e.Handled = true;
        var point = ToScreenPixels(e.GetPosition(this));
        var clicked = Distance(point, drag.StartPoint) < ClickDistance * _dpi.DpiScaleX;
        // A click ends the selection; so does one too thin to hold a pixel.
        if ((drag.Kind == DragKind.Create && clicked) || SelectionOnScreen() is not { } now || now.Width < 2 || now.Height < 2)
        {
            ClearSelection();
        }
        Cursor = CursorFor(HitTest(point));
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        _drag = default;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        // Without a selection the wheel turns pages (MainWindow).
        if (!HasSelection) return;
        e.Handled = true;
        if (_drag.Kind != DragKind.None) return;
        var zoom = Math.Clamp(_zoom.Zoom * Math.Pow(ZoomStep, e.Delta / (double)Mouse.MouseWheelDeltaForOneLine), 1, MaxZoom);
        if (zoom == _zoom.Zoom) return;
        var mouse = ToScreenPixels(e.GetPosition(this));
        _zoom = _zoom.At(zoom, mouse.X, mouse.Y);
        InvalidateVisual();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The placements zoomed (<see cref="ViewZoom.Apply"/>); keeps the move the view allows.</summary>
    private IReadOnlyList<PagePlacement> Zoomed(IReadOnlyList<PagePlacement> placements, double viewWidth, double viewHeight)
    {
        (var zoomed, _zoom) = _zoom.Apply(placements, viewWidth, viewHeight);
        return zoomed;
    }

    private static double Distance(Point a, Point b) => Math.Max(Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));

    /// <summary>What of the selection is under the point: its edges, its inside, or nothing.</summary>
    private Edges HitTest(Point point)
    {
        if (SelectionOnScreen() is not { } r) return PagesBounds is var b && point.X >= b.X && point.X <= b.Right && point.Y >= b.Y && point.Y <= b.Bottom ? Edges.None : Edges.Outside;
        var grip = Grip * _dpi.DpiScaleX;
        var withinX = point.X >= r.X - grip && point.X <= r.Right + grip;
        var withinY = point.Y >= r.Y - grip && point.Y <= r.Bottom + grip;
        if (!withinX || !withinY) return Edges.None;
        var edges = Edges.None;
        if (Math.Abs(point.X - r.X) <= grip) edges |= Edges.Left;
        else if (Math.Abs(point.X - r.Right) <= grip) edges |= Edges.Right;
        if (Math.Abs(point.Y - r.Y) <= grip) edges |= Edges.Top;
        else if (Math.Abs(point.Y - r.Bottom) <= grip) edges |= Edges.Bottom;
        if (edges != Edges.None) return edges;
        return point.X > r.X && point.X < r.Right && point.Y > r.Y && point.Y < r.Bottom ? Edges.Inside : Edges.None;
    }

    private static Cursor? CursorFor(Edges edges) => edges switch
    {
        Edges.Outside => null,
        Edges.None => Cursors.Cross,
        Edges.Inside => Cursors.SizeAll,
        Edges.Left | Edges.Top or Edges.Right | Edges.Bottom => Cursors.SizeNWSE,
        Edges.Right | Edges.Top or Edges.Left | Edges.Bottom => Cursors.SizeNESW,
        Edges.Left or Edges.Right => Cursors.SizeWE,
        _ => Cursors.SizeNS,
    };

    // ---- Drawing -------------------------------------------------------------------------

    private static readonly Brush Shade = Frozen(new SolidColorBrush(Color.FromArgb(0x90, 0, 0, 0)));
    private static readonly Pen Outline = Frozen(new Pen(Brushes.White, 1));
    private static readonly Pen Dashes = Frozen(new Pen(Brushes.Black, 1) { DashStyle = new DashStyle([4, 4], 0) });
    private static readonly Pen HandleOutline = Frozen(new Pen(Brushes.Black, 1));

    private static T Frozen<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }

    /// <summary>The pages outside the selection darkened, a dashed line around it, and its grips.</summary>
    private void DrawSelection(DrawingContext dc)
    {
        if (SelectionOnScreen() is not { } s) return;
        var bounds = PagesBounds;
        Rect ToDip(ViewRect r) => new(r.X / _dpi.DpiScaleX, r.Y / _dpi.DpiScaleY, r.Width / _dpi.DpiScaleX, r.Height / _dpi.DpiScaleY);
        var inside = ToDip(s);
        var all = ToDip(bounds);
        dc.DrawGeometry(Shade, null, new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(all), new RectangleGeometry(inside)));
        // Half a pixel in, so the lines are sharp.
        var line = new Rect(inside.X + 0.5, inside.Y + 0.5, Math.Max(0, inside.Width - 1), Math.Max(0, inside.Height - 1));
        dc.DrawRectangle(null, Outline, line);
        dc.DrawRectangle(null, Dashes, line);
        const double size = 7;
        foreach (var x in new[] { inside.Left, inside.Left + inside.Width / 2, inside.Right })
        {
            foreach (var y in new[] { inside.Top, inside.Top + inside.Height / 2, inside.Bottom })
            {
                if (x == inside.Left + inside.Width / 2 && y == inside.Top + inside.Height / 2) continue;
                dc.DrawRectangle(Brushes.White, HandleOutline, new Rect(Math.Round(x - size / 2) + 0.5, Math.Round(y - size / 2) + 0.5, size - 1, size - 1));
            }
        }
    }

    // ---- Types ---------------------------------------------------------------------------

    [Flags]
    private enum Edges
    {
        None = 0,
        Left = 1,
        Top = 2,
        Right = 4,
        Bottom = 8,
        Inside = 16,

        /// <summary>Off the pages: no selection starts here.</summary>
        Outside = 32,
    }

    private enum DragKind
    {
        None,
        Create,
        Move,
        Resize,

        /// <summary>The zoomed pages moved with the middle button (StartRect's X and Y hold the move at the start).</summary>
        Pan,
    }

    /// <param name="StartPoint">Where the button went down, in screen pixels.</param>
    /// <param name="Edges">The edges that follow the mouse when resizing.</param>
    /// <param name="StartRect">The selection when the drag started.</param>
    private readonly record struct Drag(DragKind Kind, Point StartPoint, Edges Edges, ViewRect StartRect);
}
