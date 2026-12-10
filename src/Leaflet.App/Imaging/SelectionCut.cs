using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Leaflet.Core.Viewing;

namespace Leaflet.App.Imaging;

/// <summary>
/// A picture cut out of the pages shown (the image view's selection), with the extension to write it with and a
/// file name for it.
/// </summary>
/// <param name="Extension">".jpg" when every page it comes from is a JPEG, otherwise ".png".</param>
/// <param name="Name">The first page's name in reading order, with "_切り抜き" added.</param>
public sealed record SelectionCut(BitmapSource Picture, string Extension, string Name)
{
    /// <summary>JPEG quality of a picture cut out of JPEG pages: it is encoded again, so kept high.</summary>
    public const int JpegQuality = 95;

    /// <summary>
    /// Cuts out what <paramref name="plan"/> says. One page is cut at its own pixels; across a spread the parts are
    /// drawn side by side on black, like the view. Null when a page in it failed to load. On the UI thread.
    /// </summary>
    /// <param name="pages">The pages of the spread in reading order (the plan's slots).</param>
    public static SelectionCut? Make(IReadOnlyList<PageImage> pages, CropPlan plan)
    {
        if (plan.Parts.Any(p => p.Slot >= pages.Count || pages[p.Slot].Bitmap is null)) return null;

        BitmapSource picture;
        if (plan.Parts is [var only])
        {
            var source = only.Source;
            picture = new CroppedBitmap(pages[only.Slot].Bitmap, new Int32Rect(source.X, source.Y, source.Width, source.Height));
        }
        else
        {
            var visual = new DrawingVisual();
            RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
            using (var dc = visual.RenderOpen())
            {
                dc.DrawRectangle(Brushes.Black, null, new Rect(0, 0, plan.Width, plan.Height));
                foreach (var part in plan.Parts)
                {
                    var s = part.Source;
                    var crop = new CroppedBitmap(pages[part.Slot].Bitmap, new Int32Rect(s.X, s.Y, s.Width, s.Height));
                    dc.DrawImage(crop, new Rect(part.Target.X, part.Target.Y, part.Target.Width, part.Target.Height));
                }
            }
            var target = new RenderTargetBitmap(plan.Width, plan.Height, 96, 96, PixelFormats.Pbgra32);
            target.Render(visual);
            picture = target;
        }
        // A copy of the pixels, which any thread can read: the crop still refers to the page (and the
        // drawn picture to the UI thread), and it is encoded and written on another thread.
        picture = Detach(picture);

        var first = pages[plan.Parts.Min(p => p.Slot)];
        var extension = plan.Parts.All(p => IsJpeg(pages[p.Slot].Name)) ? ".jpg" : ".png";
        return new SelectionCut(picture, extension, Path.GetFileNameWithoutExtension(first.Name) + "_切り抜き" + extension);
    }

    /// <summary>The same picture as a plain, frozen bitmap of its own pixels.</summary>
    private static BitmapSource Detach(BitmapSource source)
    {
        var stride = (source.PixelWidth * source.Format.BitsPerPixel + 7) / 8;
        var pixels = new byte[stride * source.PixelHeight];
        source.CopyPixels(pixels, stride, 0);
        var copy = BitmapSource.Create(source.PixelWidth, source.PixelHeight, 96, 96, source.Format, source.Palette, pixels, stride);
        copy.Freeze();
        return copy;
    }

    private static bool IsJpeg(string name) => Path.GetExtension(name).ToLowerInvariant() is ".jpg" or ".jpeg" or ".jpe" or ".jfif";

    /// <summary>The picture as a file of this type (".jpg" or ".png"). Any thread (the picture is frozen).</summary>
    public static byte[] Encode(BitmapSource picture, string extension)
    {
        BitmapEncoder encoder;
        if (extension == ".jpg")
        {
            // JPEG has no transparency: what is see-through becomes black, like the view's background.
            var opaque = picture.Format == PixelFormats.Gray8 || picture.Format == PixelFormats.Bgr24
                ? picture
                : new FormatConvertedBitmap(picture, PixelFormats.Bgr24, null, 0);
            encoder = new JpegBitmapEncoder { QualityLevel = JpegQuality };
            encoder.Frames.Add(BitmapFrame.Create(opaque));
        }
        else
        {
            encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(picture));
        }
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }
}
