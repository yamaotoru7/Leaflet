using Leaflet.Core.Books;

namespace Leaflet.Core.Tests;

public sealed class JpegExifTests
{
    private static readonly byte[] App1 = [0xFF, 0xE1, 0x00, 0x06, (byte)'E', (byte)'x', (byte)'i', (byte)'f'];
    private static readonly byte[] App0 = [0xFF, 0xE0, 0x00, 0x04, 0x4A, 0x46];
    private static readonly byte[] Quant = [0xFF, 0xDB, 0x00, 0x03, 0x01];
    private static readonly byte[] Scan = [0xFF, 0xDA, 0x00, 0x02, 0x12, 0xFF, 0xE1, 0x34, 0xFF, 0xD9];

    private static byte[] Jpeg(params byte[][] segments) => [0xFF, 0xD8, .. segments.SelectMany(s => s)];

    [Fact]
    public void RemovesApp1AndKeepsTheRest()
    {
        var stripped = JpegExif.Strip(Jpeg(App1, App0, App1, Quant, Scan));

        Assert.Equal(Jpeg(App0, Quant, Scan), stripped);
    }

    [Fact]
    public void LeavesTheImageDataAlone()
    {
        // The scan data contains bytes that look like an APP1 marker; they are not segments.
        var stripped = JpegExif.Strip(Jpeg(App1, Scan));

        Assert.Equal(Jpeg(Scan), stripped);
    }

    [Fact]
    public void NullWithoutExif() => Assert.Null(JpegExif.Strip(Jpeg(App0, Quant, Scan)));

    [Fact]
    public void NullForOtherFormats() => Assert.Null(JpegExif.Strip([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A]));

    [Fact]
    public void NullForABrokenSegmentLength() =>
        Assert.Null(JpegExif.Strip(Jpeg([0xFF, 0xE1, 0x7F, 0xFF, 0x00])));
}
