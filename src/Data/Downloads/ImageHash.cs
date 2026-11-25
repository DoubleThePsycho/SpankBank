using System.Numerics;
using SkiaSharp;

namespace SpankBank.Data.Downloads;

/// <summary>
/// A 64-bit "difference hash" of a picture: the image is shrunk (by averaging, every source pixel counts) to 9x8 grey pixels and each bit
/// says whether a pixel is brighter than its right-hand neighbour. The same picture at another size or compression gives (nearly) the same bits, so the number of bits that
/// differ between two hashes tells how alike two pictures look. Used to suggest which post an uploaded file is a version of.
/// </summary>
public static class ImageHash
{
    /// <summary>Bumped when the way a hash is made changes; the stored hashes of another version are dropped and made again.</summary>
    public const int Version = 2;

    /// <summary>Hashes that differ in this many bits or fewer are shown as "similar" (of 64).</summary>
    public const int DefaultMaxDistance = 10;

    /// <summary>The hash of an image file, or null when it cannot be decoded as one (video, flash, a broken file).</summary>
    public static long? Compute(string path)
    {
        try
        {
            using var codec = SKCodec.Create(path);
            if (codec is null || codec.Info.Width < 2 || codec.Info.Height < 2) return null;

            // Decode straight to RGBA, and for formats that can (jpeg, webp) at a fraction of the size: a hash of 9x8 cells needs no
            // 50-megapixel bitmap in memory, and a thousand uploads at once must not take gigabytes.
            var size = codec.Info.Size;
            var shortSide = Math.Min(size.Width, size.Height);
            if (shortSide >= 2 * MinDecodeSide)
            {
                var scaled = codec.GetScaledDimensions(Math.Max(MinDecodeSide / (float)shortSide, 1f / 8));
                if (scaled.Width >= 2 && scaled.Height >= 2) size = scaled;
            }
            var info = new SKImageInfo(size.Width, size.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
            using var bitmap = new SKBitmap(info);
            return codec.GetPixels(info, bitmap.GetPixels()) is SKCodecResult.Success or SKCodecResult.IncompleteInput
                ? FromGrey(Grey(bitmap))
                : null;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException) { return null; }
    }

    /// <summary>Pictures are decoded at no less than this many pixels on the short side when the format can decode smaller.</summary>
    private const int MinDecodeSide = 256;

    /// <summary>
    /// Whether a hash says anything: a plain picture (one colour, a smooth fade) has (nearly) all bits the same and would "look like" every
    /// other plain picture, so such hashes are neither stored for comparison nor looked up.
    /// </summary>
    public static bool HasDetail(long hash)
    {
        var set = BitOperations.PopCount((ulong)hash);
        return set >= MinDetailBits && set <= 64 - MinDetailBits;
    }

    private const int MinDetailBits = 6;

    /// <summary>Two neighbouring cells count as different only when their brightness differs by more than this (of 255): flat areas give a steady 0, not rounding noise.</summary>
    private const double Margin = 0.5;

    /// <summary>Bits that differ between two hashes, 0 to 64.</summary>
    public static int Distance(long a, long b) => BitOperations.PopCount((ulong)(a ^ b));

    /// <summary>How alike two hashes are, 0 to 1.</summary>
    public static double Similarity(int distance) => 1.0 - distance / 64.0;

    /// <summary>
    /// The 9x8 grid as brightness values: each cell is the average of the source pixels it covers (partial pixels weighted), with transparent
    /// pixels drawn on white (a PNG with an alpha channel must not hash by its hidden colours). Skia's own shrink to 9x8 skips pixels and
    /// made even a lossless copy at another size differ by about 6 of 64 bits.
    /// </summary>
    private static double[,] Grey(SKBitmap image)
    {
        const int Columns = 9, Rows = 8;
        var width = image.Width;
        var height = image.Height;
        var pixels = image.GetPixelSpan();
        var premultiplied = image.AlphaType != SKAlphaType.Unpremul;
        var sum = new double[Columns, Rows];
        var weight = new double[Columns, Rows];

        for (var y = 0; y < height; y++)
        {
            double top = y * Rows / (double)height, bottom = (y + 1) * Rows / (double)height;
            int firstRow = (int)top, lastRow = Math.Min(Rows - 1, (int)bottom);
            for (var x = 0; x < width; x++)
            {
                var i = (y * width + x) * 4;
                var alpha = pixels[i + 3] / 255.0;
                var white = 255 * (1 - alpha);
                var scale = premultiplied ? 1.0 : alpha;
                var grey = 0.299 * (pixels[i] * scale + white) + 0.587 * (pixels[i + 1] * scale + white) + 0.114 * (pixels[i + 2] * scale + white);

                double left = x * Columns / (double)width, right = (x + 1) * Columns / (double)width;
                int firstColumn = (int)left, lastColumn = Math.Min(Columns - 1, (int)right);
                for (var row = firstRow; row <= lastRow; row++)
                {
                    var rowCover = Math.Min(bottom, row + 1) - Math.Max(top, row);
                    if (rowCover <= 0) continue;
                    for (var column = firstColumn; column <= lastColumn; column++)
                    {
                        var cover = (Math.Min(right, column + 1) - Math.Max(left, column)) * rowCover;
                        if (cover <= 0) continue;
                        sum[column, row] += grey * cover;
                        weight[column, row] += cover;
                    }
                }
            }
        }

        for (var row = 0; row < Rows; row++)
            for (var column = 0; column < Columns; column++)
                sum[column, row] /= weight[column, row] > 0 ? weight[column, row] : 1;
        return sum;
    }

    /// <summary>The hash of a 9x8 grid of brightness values (public so tests can build pictures without an image file).</summary>
    public static long FromGrey(double[,] grid)
    {
        ulong bits = 0;
        for (var y = 0; y < 8; y++)
            for (var x = 0; x < 8; x++)
            {
                bits <<= 1;
                if (grid[x, y] > grid[x + 1, y] + Margin) bits |= 1;
            }
        return (long)bits;
    }
}
