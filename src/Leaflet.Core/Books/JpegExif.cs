namespace Leaflet.Core.Books;

/// <summary>
/// Removes the Exif segments from a JPEG. Some tools write Exif that does not follow the spec
/// (for example the thumbnail's Compression tag as LONG instead of SHORT), and the WIC JPEG decoder
/// then refuses the whole image. The pixels are fine, so a page that fails is decoded again without its Exif.
/// </summary>
public static class JpegExif
{
    private const byte Marker = 0xFF;
    private const byte StartOfImage = 0xD8;
    private const byte StartOfScan = 0xDA;
    private const byte App1 = 0xE1;

    /// <summary>
    /// The JPEG without its APP1 (Exif and XMP) segments, or null when the bytes are not a JPEG
    /// or have no APP1 segment before the image data.
    /// </summary>
    public static byte[]? Strip(byte[] jpeg)
    {
        if (jpeg.Length < 4 || jpeg[0] != Marker || jpeg[1] != StartOfImage) return null;

        using var output = new MemoryStream(jpeg.Length);
        output.Write(jpeg, 0, 2);
        var removed = false;
        var position = 2;
        while (position + 4 <= jpeg.Length)
        {
            if (jpeg[position] != Marker) return null;
            var marker = jpeg[position + 1];
            if (marker == Marker)
            {
                // Fill bytes before a marker.
                position++;
                continue;
            }
            if (marker == StartOfScan) break;
            var length = (jpeg[position + 2] << 8) | jpeg[position + 3];
            if (length < 2 || position + 2 + length > jpeg.Length) return null;
            if (marker == App1) removed = true;
            else output.Write(jpeg, position, 2 + length);
            position += 2 + length;
        }
        if (!removed) return null;
        output.Write(jpeg, position, jpeg.Length - position);
        return output.ToArray();
    }
}
