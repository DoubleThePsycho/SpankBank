using System.Numerics;
using SkiaSharp;

namespace SpankBank.Data.Downloads;

/// <summary>
/// A 64-bit "difference hash" of a picture: the image is shrunk to 9x8 grey pixels and each bit says whether a pixel is brighter than
/// its right-hand neighbour. The same picture at another size or compression gives (nearly) the same bits, so the number of bits that
/// differ between two hashes tells how alike two pictures look. Used to suggest which post an uploaded file is a version of.
/// </summary>
public static class ImageHash
{
    /// <summary>Hashes that differ in this many bits or fewer are shown as "looks like" (of 64).</summary>
    public const int DefaultMaxDistance = 10;

    /// <summary>The hash of an image file, or null when it cannot be decoded as one (video, flash, a broken file).</summary>
    public static long? Compute(string path)
    {
        SKBitmap? source;
        try { source = SKBitmap.Decode(path); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException) { return null; }
        if (source is null) return null;

        using (source)
        {
            if (source.Width < 2 || source.Height < 2) return null;
            using var small = source.Resize(new SKImageInfo(9, 8, SKColorType.Rgba8888, SKAlphaType.Unpremul), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
            if (small is null) return null;
            return FromGrey(Grey(small));
        }
    }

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

    /// <summary>Bits that differ between two hashes, 0 to 64.</summary>
    public static int Distance(long a, long b) => BitOperations.PopCount((ulong)(a ^ b));

    /// <summary>How alike two hashes are, 0 to 1.</summary>
    public static double Similarity(int distance) => 1.0 - distance / 64.0;

    /// <summary>The 9x8 grid as brightness values, transparent pixels drawn on white (a PNG with an alpha channel must not hash by its hidden colours).</summary>
    private static double[,] Grey(SKBitmap small)
    {
        var grid = new double[9, 8];
        for (var y = 0; y < 8; y++)
            for (var x = 0; x < 9; x++)
            {
                var pixel = small.GetPixel(x, y);
                var alpha = pixel.Alpha / 255.0;
                var red = pixel.Red * alpha + 255 * (1 - alpha);
                var green = pixel.Green * alpha + 255 * (1 - alpha);
                var blue = pixel.Blue * alpha + 255 * (1 - alpha);
                grid[x, y] = 0.299 * red + 0.587 * green + 0.114 * blue;
            }
        return grid;
    }

    /// <summary>The hash of a 9x8 grid of brightness values (public so tests can build pictures without an image file).</summary>
    public static long FromGrey(double[,] grid)
    {
        ulong bits = 0;
        for (var y = 0; y < 8; y++)
            for (var x = 0; x < 8; x++)
            {
                bits <<= 1;
                if (grid[x, y] > grid[x + 1, y]) bits |= 1;
            }
        return (long)bits;
    }
}
