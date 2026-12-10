using Leaflet.Core.Viewing;

namespace Leaflet.Core.Tests;

public class SpreadCropTests
{
    [Fact]
    public void OnePageIsCutAtItsOwnPixels()
    {
        // A 1000x2000 page drawn at half size at (100, 0).
        PagePlacement[] placements = [new(0, 100, 0, 500, 1000, 0.5)];
        var plan = SpreadCrop.Plan(placements, [(1000, 2000)], new ViewRect(150, 100, 200, 300));

        Assert.NotNull(plan);
        var part = Assert.Single(plan.Parts);
        Assert.Equal(new PixelRect(100, 200, 400, 600), part.Source);
        Assert.Equal((400, 600), (plan.Width, plan.Height));
        Assert.Equal(new ViewRect(0, 0, 400, 600), part.Target);
    }

    [Fact]
    public void TheBackgroundAroundThePageIsLeftOut()
    {
        PagePlacement[] placements = [new(0, 100, 0, 500, 1000, 0.5)];
        var plan = SpreadCrop.Plan(placements, [(1000, 2000)], new ViewRect(0, -50, 300, 2000));

        Assert.NotNull(plan);
        Assert.Equal(new PixelRect(0, 0, 400, 2000), Assert.Single(plan.Parts).Source);
    }

    [Fact]
    public void NothingOnAPageCutsNothing()
    {
        PagePlacement[] placements = [new(0, 100, 0, 500, 1000, 0.5)];
        Assert.Null(SpreadCrop.Plan(placements, [(1000, 2000)], new ViewRect(0, 0, 90, 300)));
        Assert.Null(SpreadCrop.Plan(placements, [(1000, 2000)], new ViewRect(200, 200, 0.2, 0.2)));
    }

    [Fact]
    public void ASelectionAcrossASpreadJoinsBothPages()
    {
        // Right binding: slot 1 on the left, slot 0 on the right, both 800x1200 at half size.
        var placements = SpreadLayout.Compute([(800, 1200), (800, 1200)], 800, 600, new LayoutOptions());
        var plan = SpreadCrop.Plan(placements, [(800, 1200), (800, 1200)], new ViewRect(300, 100, 200, 300));

        Assert.NotNull(plan);
        Assert.Equal((400, 600), (plan.Width, plan.Height));
        Assert.Equal([1, 0], plan.Parts.Select(p => p.Slot));
        Assert.Equal(new PixelRect(600, 200, 200, 600), plan.Parts[0].Source);
        Assert.Equal(new ViewRect(0, 0, 200, 600), plan.Parts[0].Target);
        Assert.Equal(new PixelRect(0, 200, 200, 600), plan.Parts[1].Source);
        Assert.Equal(new ViewRect(200, 0, 200, 600), plan.Parts[1].Target);
    }

    [Fact]
    public void PagesOfDifferentScalesKeepTheFinerPixels()
    {
        // Left page 1000 px wide drawn at 0.25, right page 500 px wide drawn at 0.5: both 250 on screen.
        PagePlacement[] placements = [new(1, 0, 0, 250, 250, 0.25), new(0, 250, 0, 250, 250, 0.5)];
        var plan = SpreadCrop.Plan(placements, [(500, 500), (1000, 1000)], new ViewRect(0, 0, 500, 250));

        Assert.NotNull(plan);
        Assert.Equal((2000, 1000), (plan.Width, plan.Height));
        Assert.Equal(new ViewRect(0, 0, 1000, 1000), plan.Parts[0].Target);
        Assert.Equal(new ViewRect(1000, 0, 1000, 1000), plan.Parts[1].Target);
        Assert.Equal(new PixelRect(0, 0, 500, 500), plan.Parts[1].Source);
    }

    [Fact]
    public void CornersMakeARectangleInEitherDirection()
    {
        var bounds = new ViewRect(0, 0, 1000, 1000);
        Assert.Equal(new ViewRect(100, 200, 300, 400), SpreadCrop.FromCorners(400, 600, 100, 200, bounds));
        Assert.Equal(new ViewRect(0, 0, 400, 600), SpreadCrop.FromCorners(400, 600, -50, -10, bounds));
    }

    [Fact]
    public void TheTitleShapeFollowsTheLongerDragAndStaysInside()
    {
        var bounds = new ViewRect(0, 0, 1000, 1000);
        Assert.Equal(new ViewRect(100, 100, 300, 400), SpreadCrop.FromCorners(100, 100, 400, 150, bounds, SpreadCrop.TitleRatio));
        Assert.Equal(new ViewRect(100, 100, 300, 400), SpreadCrop.FromCorners(100, 100, 120, 500, bounds, SpreadCrop.TitleRatio));
        // Up and to the left from (700, 500): only 500 of height left.
        Assert.Equal(new ViewRect(325, 0, 375, 500), SpreadCrop.FromCorners(700, 500, 0, 0, bounds, SpreadCrop.TitleRatio));
    }

    [Fact]
    public void MovingKeepsTheSizeInsideTheBounds()
    {
        var bounds = new ViewRect(0, 0, 1000, 1000);
        Assert.Equal(new ViewRect(800, 0, 200, 100), SpreadCrop.Move(new ViewRect(500, 50, 200, 100), 600, -100, bounds));
    }

    [Fact]
    public void ZoomingKeepsThePointUnderTheMouse()
    {
        // Two pages filling a 1000x500 view.
        PagePlacement[] placements = [new(1, 0, 0, 500, 500, 0.5), new(0, 500, 0, 500, 500, 0.5)];
        var zoom = ViewZoom.None.At(2, 700, 100);
        var (zoomed, kept) = zoom.Apply(placements, 1000, 500);

        Assert.Equal(zoom, kept);  // inside the limits: kept as asked
        // The point (700, 100) was 200 into the right page, 100 down: it still is under (700, 100).
        var right = zoomed[1];
        Assert.Equal(1.0, right.Scale, 6);
        Assert.Equal(700, right.X + 200 * 2, 6);
        Assert.Equal(100, right.Y + 100 * 2, 6);

        // Zooming in again at another point, then back out, ends where it started.
        var back = kept.At(4, 300, 400).At(1, 10, 10);
        Assert.Equal(ViewZoom.None, back);
        Assert.Same(placements, back.Apply(placements, 1000, 500).Placements);
    }

    [Fact]
    public void ZoomedPagesStayOnScreen()
    {
        PagePlacement[] placements = [new(0, 250, 0, 500, 500, 0.5)];
        // Zoomed at the top left corner and moved too far: the pages still cover the view.
        var (zoomed, kept) = new ViewZoom(2, 400, 300).Apply(placements, 1000, 500);
        Assert.Equal(0, zoomed[0].X, 6);
        Assert.Equal(0, zoomed[0].Y, 6);
        Assert.Equal(-500, kept.PanX, 6);
        // Narrower than the view after zooming: centred across.
        var (small, _) = new ViewZoom(1.5, -900, 0).Apply(placements, 1000, 500);
        Assert.Equal((1000 - 750) / 2.0, small[0].X, 6);
    }
}
