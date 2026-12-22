using Leaflet.Core.Viewing;

namespace Leaflet.Core.Tests;

public class EdgeSnapTests
{
    private const int Size = 400;

    /// <summary>A 400x400 page drawn at half size at (100, 0).</summary>
    private static readonly PagePlacement[] Page = [new(0, 100, 0, 200, 200, 0.5)];

    private static EdgeSnap Snap(Func<int, int, int> gray, PagePlacement[]? placements = null, double range = 8) =>
        new(placements ?? Page, [.. (placements ?? Page).Select(_ => (Size, Size))], (_, r) =>
        {
            var pixels = new byte[r.Width * r.Height * 4];
            for (var i = 0; i < pixels.Length; i++) pixels[i] = (byte)gray(r.X + i / 4 % r.Width, r.Y + i / 4 / r.Width);
            return pixels;
        }, range);

    /// <summary>A gray panel from (101, 81) to (301, 321) on white: (150.5, 40.5) to (250.5, 160.5) on screen.</summary>
    private static int Panel(int x, int y) => x is >= 101 and < 301 && y is >= 81 and < 321 ? 100 : 255;

    private static readonly ViewRect PanelOnScreen = ViewRect.FromEdges(150.5, 40.5, 250.5, 160.5);

    [Fact]
    public void ANewSelectionSnapsAllItsEdgesWhicheverWayItIsDragged()
    {
        Assert.Equal(PanelOnScreen, Snap(Panel).FromCorners(146, 45, 255, 156, snapAnchor: true));
        Assert.Equal(PanelOnScreen, Snap(Panel).FromCorners(255, 156, 146, 45, snapAnchor: true));
    }

    [Fact]
    public void TheFixedCornerStaysWhenResizing()
    {
        Assert.Equal(ViewRect.FromEdges(146, 45, 250.5, 160.5), Snap(Panel).FromCorners(146, 45, 255, 156, snapAnchor: false));
    }

    [Fact]
    public void NothingNearLeavesTheEdgesAlone()
    {
        Assert.Equal(ViewRect.FromEdges(130, 20, 270, 180), Snap(Panel).FromCorners(130, 20, 270, 180, snapAnchor: true));
    }

    [Fact]
    public void TextureDoesNotCatchAnEdge()
    {
        // Stripes, and noise.
        Assert.Equal(200, Snap((x, _) => x / 2 % 2 * 255).EdgeX(200, 120, 20, 180));
        Assert.Equal(200, Snap((x, y) => (x * 7919 ^ y * 104729) * 31 >> 3 & 255).EdgeX(200, 120, 20, 180));
    }

    [Fact]
    public void ASpotBesideTheEdgeDoesNotCatchIt()
    {
        Assert.Equal(200, Snap((x, y) => x >= 206 && y is > 100 and < 120 ? 0 : 255).EdgeX(200, 120, 20, 180));
    }

    [Fact]
    public void AFaintChangeIsEnoughWhenItRunsAllAlong()
    {
        Assert.Equal(203, Snap((x, _) => x >= 206 ? 235 : 255).EdgeX(200, 120, 20, 180));
    }

    [Fact]
    public void ZoomedInABlurredChangeSnapsToItsMiddle()
    {
        PagePlacement[] zoomed = [new(0, 0, 0, 1600, 1600, 4)];
        int[] ramp = [255, 230, 25, 0];
        // Between the pixels 101 and 102.
        Assert.Equal(408, Snap((x, _) => ramp[Math.Clamp(x - 100, 0, 3)], zoomed).EdgeX(402, 100, 100, 900));
    }

    [Fact]
    public void AThinLineCatchesItsNearerSide()
    {
        static int Line(int x, int y) => x is >= 200 and < 206 ? 0 : 255;
        Assert.Equal(200, Snap(Line).EdgeX(198, 120, 20, 180));
        Assert.Equal(203, Snap(Line).EdgeX(205, 120, 20, 180));
    }

    [Fact]
    public void MovingKeepsTheSize()
    {
        var moved = Snap(Panel).Move(new ViewRect(153, 44, 60, 60));
        Assert.Equal(new ViewRect(150.5, 40.5, 60, 60), moved);
    }

    [Fact]
    public void ARatioIsKept()
    {
        var rect = Snap(Panel).FromCorners(160, 45, 247, 100, snapAnchor: false, SpreadCrop.TitleRatio);
        Assert.Equal(160, rect.X);
        Assert.Equal(SpreadCrop.TitleRatio, rect.Width / rect.Height, 6);
        Assert.True(Math.Abs(rect.Right - 250.5) < 1e-6 || Math.Abs(rect.Bottom - 160.5) < 1e-6);
    }

    [Fact]
    public void TheEndOfThePagesIsReachedPastAChangeNearIt()
    {
        // A margin of 4 screen pixels.
        var snap = Snap((x, _) => x < 392 ? 0 : 255);
        Assert.Equal(300, snap.EdgeX(300, 120, 20, 180));
        Assert.Equal(296, snap.EdgeX(295, 120, 20, 180));
    }

    [Fact]
    public void TheJoinOfTwoPagesCatchesAnEdge()
    {
        PagePlacement[] spread = [new(0, 200, 0, 200, 200, 0.5), new(1, 0, 0, 200, 200, 0.5)];
        Assert.Equal(200, Snap((_, _) => 255, spread).EdgeX(205, 20, 20, 180));
    }

    [Fact]
    public void AChangeAcrossBothPagesCatchesAnEdge()
    {
        PagePlacement[] spread = [new(0, 200, 0, 200, 200, 0.5), new(1, 0, 0, 200, 200, 0.5)];
        Assert.Equal(100, Snap((_, y) => y < 200 ? 255 : 0, spread).EdgeY(104, 20, 50, 350));
    }

    [Fact]
    public void TwoEdgesDoNotFallOnTheSameLine()
    {
        var rect = Snap((x, _) => x < 200 ? 0 : 255).FromCorners(197, 20, 204, 180, snapAnchor: true);
        Assert.True(rect.Width >= 2);
    }

    [Fact]
    public void APageThatCannotBeReadIsLeftAlone()
    {
        var snap = new EdgeSnap(Page, [(0, 0)], (_, _) => null, 8);
        Assert.Equal(200, snap.EdgeX(200, 120, 20, 180));
    }
}
