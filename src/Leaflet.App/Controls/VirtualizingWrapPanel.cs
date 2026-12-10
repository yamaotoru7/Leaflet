using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace Leaflet.App.Controls;

/// <summary>
/// A wrap panel for items that are all the same size, which makes the containers only for the items on
/// screen and a screen before and after it (for the arrow keys and the thumbnails of the next screen).
/// </summary>
/// <remarks>
/// A plain WrapPanel makes and lays out every item at once, which kept a folder of thousands of books
/// waiting seconds before its first screen showed. Scrolls vertically only, in pixels; the size of the
/// first item made is the size of all.
/// </remarks>
public sealed class VirtualizingWrapPanel : VirtualizingPanel, IScrollInfo
{
    /// <summary>Pixels per line of the scroll bar's arrows, and per notch of the wheel, as a ScrollViewer scrolls by itself.</summary>
    private const double LineHeight = 16;
    private const double WheelHeight = 48;

    private Size _itemSize;
    private Size _extent;
    private Size _viewport;
    private double _offset;

    private int PerRow => _itemSize.Width <= 0 ? 1 : Math.Max(1, (int)(_viewport.Width / _itemSize.Width));

    protected override Size MeasureOverride(Size availableSize)
    {
        var children = InternalChildren;  // makes the generator ready
        var count = ItemsControl.GetItemsOwner(this)?.Items.Count ?? 0;
        var viewport = new Size(
            double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width,
            double.IsInfinity(availableSize.Height) ? 0 : availableSize.Height);

        if (count == 0)
        {
            RemoveAll();
            UpdateScrollInfo(viewport, new Size(viewport.Width, 0));
            return viewport;
        }

        // The size may change (Ctrl+wheel): measured afresh, and the range made again once if it did.
        for (var pass = 0; pass < 3; pass++)
        {
            _viewport = viewport;
            var (first, last) = Range(count);
            Realize(first, last);
            var measured = children.Count > 0 ? children[0].DesiredSize : _itemSize;
            Clean(first, last);
            if (measured == _itemSize) break;
            _itemSize = measured;
        }

        var rows = (count + PerRow - 1) / PerRow;
        UpdateScrollInfo(viewport, new Size(viewport.Width, rows * _itemSize.Height));
        return viewport;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var generator = ItemContainerGenerator;
        var perRow = PerRow;
        for (var i = 0; i < InternalChildren.Count; i++)
        {
            var index = generator.IndexFromGeneratorPosition(new GeneratorPosition(i, 0));
            var (row, column) = Math.DivRem(index, perRow);
            InternalChildren[i].Arrange(new Rect(column * _itemSize.Width, row * _itemSize.Height - _offset, _itemSize.Width, _itemSize.Height));
        }
        return finalSize;
    }

    /// <summary>The items to make: those on screen, and a screen before and after.</summary>
    private (int First, int Last) Range(int count)
    {
        if (_itemSize.Height <= 0) return (0, 0);  // the size is not known yet: one item tells it
        var perRow = PerRow;
        var top = Math.Max(0, _offset - _viewport.Height);
        var bottom = _offset + _viewport.Height * 2;
        var first = (int)(top / _itemSize.Height) * perRow;
        var last = (int)Math.Ceiling(bottom / _itemSize.Height) * perRow - 1;
        return (Math.Min(first, count - 1), Math.Min(last, count - 1));
    }

    private void Realize(int first, int last)
    {
        var generator = ItemContainerGenerator;
        var start = generator.GeneratorPositionFromIndex(first);
        var childIndex = start.Offset == 0 ? start.Index : start.Index + 1;
        using (generator.StartAt(start, GeneratorDirection.Forward, allowStartAtRealizedItem: true))
        {
            for (var index = first; index <= last; index++, childIndex++)
            {
                if (generator.GenerateNext(out var isNew) is not UIElement child) break;
                if (isNew)
                {
                    if (childIndex >= InternalChildren.Count) AddInternalChild(child);
                    else InsertInternalChild(childIndex, child);
                    generator.PrepareItemContainer(child);
                }
                child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            }
        }
    }

    /// <summary>Drops the containers outside the range, except the one with the keyboard focus.</summary>
    private void Clean(int first, int last)
    {
        var generator = ItemContainerGenerator;
        for (var i = InternalChildren.Count - 1; i >= 0; i--)
        {
            var position = new GeneratorPosition(i, 0);
            var index = generator.IndexFromGeneratorPosition(position);
            if (index >= first && index <= last) continue;
            if (InternalChildren[i].IsKeyboardFocusWithin) continue;
            generator.Remove(position, 1);
            RemoveInternalChildRange(i, 1);
        }
    }

    private void RemoveAll()
    {
        if (InternalChildren.Count == 0) return;
        ItemContainerGenerator.RemoveAll();
        RemoveInternalChildRange(0, InternalChildren.Count);
    }

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
        switch (args.Action)
        {
            case NotifyCollectionChangedAction.Remove:
            case NotifyCollectionChangedAction.Replace:
            case NotifyCollectionChangedAction.Move:
                RemoveInternalChildRange(args.Position.Index, args.ItemUICount);
                break;
            case NotifyCollectionChangedAction.Reset:
                // Another folder: from the top.
                RemoveInternalChildRange(0, InternalChildren.Count);
                _offset = 0;
                ScrollOwner?.InvalidateScrollInfo();
                break;
        }
        base.OnItemsChanged(sender, args);
    }

    // ---- Bringing an item into view (ScrollIntoView, the keys) ---------------------------

    protected override void BringIndexIntoView(int index)
    {
        if (index < 0) return;
        if (_itemSize.Height <= 0) UpdateLayout();  // the size is needed to know where the item is
        ShowRow(index / PerRow);
    }

    public Rect MakeVisible(Visual visual, Rect rectangle)
    {
        for (var i = 0; i < InternalChildren.Count; i++)
        {
            var child = InternalChildren[i];
            if (child != visual && !child.IsAncestorOf(visual)) continue;
            var index = ItemContainerGenerator.IndexFromGeneratorPosition(new GeneratorPosition(i, 0));
            if (index >= 0) ShowRow(index / PerRow);
            break;
        }
        return rectangle;
    }

    private void ShowRow(int row)
    {
        var top = row * _itemSize.Height;
        var bottom = top + _itemSize.Height;
        if (top < _offset) SetVerticalOffset(top);
        else if (bottom > _offset + _viewport.Height) SetVerticalOffset(bottom - _viewport.Height);
    }

    // ---- IScrollInfo -------------------------------------------------------------------

    public ScrollViewer? ScrollOwner { get; set; }

    public bool CanHorizontallyScroll { get; set; }

    public bool CanVerticallyScroll { get; set; }

    public double ExtentWidth => _extent.Width;

    public double ExtentHeight => _extent.Height;

    public double ViewportWidth => _viewport.Width;

    public double ViewportHeight => _viewport.Height;

    public double HorizontalOffset => 0;

    public double VerticalOffset => _offset;

    public void SetHorizontalOffset(double offset)
    {
    }

    public void SetVerticalOffset(double offset)
    {
        offset = Math.Max(0, Math.Min(offset, _extent.Height - _viewport.Height));
        if (double.IsNaN(offset) || offset == _offset) return;
        _offset = offset;
        ScrollOwner?.InvalidateScrollInfo();
        InvalidateMeasure();
    }

    private void UpdateScrollInfo(Size viewport, Size extent)
    {
        _viewport = viewport;
        _extent = extent;
        // The window grew or the items shrank: the bottom stays at the bottom.
        _offset = Math.Max(0, Math.Min(_offset, _extent.Height - _viewport.Height));
        ScrollOwner?.InvalidateScrollInfo();
    }

    public void LineUp() => SetVerticalOffset(_offset - LineHeight);

    public void LineDown() => SetVerticalOffset(_offset + LineHeight);

    public void PageUp() => SetVerticalOffset(_offset - _viewport.Height);

    public void PageDown() => SetVerticalOffset(_offset + _viewport.Height);

    public void MouseWheelUp() => SetVerticalOffset(_offset - WheelHeight);

    public void MouseWheelDown() => SetVerticalOffset(_offset + WheelHeight);

    public void LineLeft()
    {
    }

    public void LineRight()
    {
    }

    public void PageLeft()
    {
    }

    public void PageRight()
    {
    }

    public void MouseWheelLeft()
    {
    }

    public void MouseWheelRight()
    {
    }
}
