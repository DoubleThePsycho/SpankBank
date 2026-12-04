using SkiaSharp;
using SpankBank.Data.Downloads;

namespace SpankBank.Tests;

public class SimilarImagesTests : IDisposable
{
    private readonly TempDatabases _db = new();
    private readonly string _media = Path.Combine(Path.GetTempPath(), "spankbank-media-" + Guid.NewGuid().ToString("N"));
    private readonly SimilarImages _similar;

    public SimilarImagesTests()
    {
        Directory.CreateDirectory(_media);
        _similar = new SimilarImages(_db.Paths);
    }

    public void Dispose()
    {
        _db.Dispose();
        try { Directory.Delete(_media, recursive: true); } catch (IOException) { }
    }

    /// <summary>A picture made of blocks placed by fraction of the size, so the same picture can be drawn at any size.</summary>
    private static void Draw(string path, int width, int height, int variant)
    {
        using var bitmap = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.White);
            using var dark = new SKPaint { Color = new SKColor(20, 20, 60) };
            using var mid = new SKPaint { Color = new SKColor(150, 90, 40) };
            if (variant == 0)
            {
                canvas.DrawRect(width * 0.05f, height * 0.10f, width * 0.40f, height * 0.50f, dark);
                canvas.DrawRect(width * 0.60f, height * 0.55f, width * 0.35f, height * 0.40f, mid);
                canvas.DrawRect(width * 0.30f, height * 0.70f, width * 0.10f, height * 0.20f, dark);
            }
            else
            {
                canvas.DrawRect(width * 0.55f, height * 0.05f, width * 0.40f, height * 0.30f, mid);
                canvas.DrawRect(width * 0.05f, height * 0.60f, width * 0.60f, height * 0.30f, dark);
                canvas.DrawRect(width * 0.40f, height * 0.30f, width * 0.15f, height * 0.25f, dark);
            }
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var data = SKImage.FromBitmap(bitmap).Encode(SKEncodedImageFormat.Png, 100);
        using var file = File.Create(path);
        data.SaveTo(file);
    }

    private static string Md5(char c) => new(c, 32);

    private string Original(string md5) => MediaPaths.Original(_media, md5, "png");

    private void LocalPost(long id, string md5, bool saved = true) =>
        _db.Execute(_db.Paths.DeviceDatabasePath,
            $"INSERT INTO Posts (Id, CreatedAt, UpdatedAt, Md5, FileExt, ImageWidth, ImageHeight, SavedAt, Status) VALUES ({id}, '2024-01-01', '2024-01-01', '{md5}', 'png', 400, 300, {(saved ? "'2026-01-01T00:00:00+00:00'" : "NULL")}, 1);");

    [Fact]
    public void The_same_picture_at_another_size_is_close_and_another_picture_is_not()
    {
        var dir = Path.Combine(_media, "t");
        Draw(Path.Combine(dir, "a-small.png"), 400, 300, 0);
        Draw(Path.Combine(dir, "a-big.png"), 1600, 1200, 0);
        Draw(Path.Combine(dir, "b.png"), 400, 300, 1);

        var small = ImageHash.Compute(Path.Combine(dir, "a-small.png"))!.Value;
        var big = ImageHash.Compute(Path.Combine(dir, "a-big.png"))!.Value;
        var other = ImageHash.Compute(Path.Combine(dir, "b.png"))!.Value;

        Assert.True(ImageHash.Distance(small, big) <= 4, $"same picture: {ImageHash.Distance(small, big)} bits apart");
        Assert.True(ImageHash.Distance(small, other) > ImageHash.DefaultMaxDistance, $"other picture: {ImageHash.Distance(small, other)} bits apart");
    }

    [Fact]
    public void A_plain_picture_matches_nothing()
    {
        LocalPost(1, Md5('a'));
        LocalPost(2, Md5('b'));
        foreach (var md5 in new[] { Md5('a'), Md5('b') })
        {
            using var bitmap = new SKBitmap(100, 100);
            bitmap.Erase(md5 == Md5('a') ? SKColors.Red : SKColors.Blue);
            Directory.CreateDirectory(Path.GetDirectoryName(Original(md5))!);
            using var data = SKImage.FromBitmap(bitmap).Encode(SKEncodedImageFormat.Png, 100);
            using var file = File.Create(Original(md5));
            data.SaveTo(file);
        }
        _similar.IndexMissing(_media, 100);

        var hash = ImageHash.Compute(Original(Md5('a')))!.Value;
        Assert.False(ImageHash.HasDetail(hash));
        Assert.Empty(_similar.Find(hash));
    }

    [Fact]
    public void A_file_that_is_not_an_image_has_no_hash()
    {
        var path = Path.Combine(_media, "junk.png");
        File.WriteAllText(path, "not an image");
        Assert.Null(ImageHash.Compute(path));
    }

    [Fact]
    public void Indexing_hashes_local_posts_and_extra_files_and_skips_what_is_binned_or_missing()
    {
        LocalPost(1, Md5('a'));
        LocalPost(2, Md5('b'));
        LocalPost(3, Md5('c'), saved: false);   // binned: not on the device any more
        LocalPost(4, Md5('d'));                 // file not on disk
        LocalPost(5, Md5('e'));                 // not an image
        Draw(Original(Md5('a')), 400, 300, 0);
        Draw(Original(Md5('b')), 400, 300, 1);
        Draw(Original(Md5('c')), 400, 300, 0);
        Directory.CreateDirectory(Path.GetDirectoryName(Original(Md5('e')))!);
        File.WriteAllText(Original(Md5('e')), "broken");

        // an extra file of post 2
        Draw(Original(Md5('f')), 800, 600, 0);
        _db.Execute(_db.Paths.AppDatabasePath, $"INSERT INTO ExtraFiles (Md5, Ext, Width, Height, AddedAt) VALUES ('{Md5('f')}', 'png', 800, 600, '2026-01-01');");
        _db.Execute(_db.Paths.AppDatabasePath, $"INSERT INTO PostExtraFiles (PostId, Md5, Position) VALUES (2, '{Md5('f')}', 0);");

        Assert.Equal(4, _similar.IndexMissing(_media, 100)); // a, b, e (unreadable, no hash) and the extra file f
        Assert.Equal(0, _similar.IndexMissing(_media, 100)); // nothing left to do; the missing file is not an endless loop

        Assert.Equal(3, _db.Scalar(_db.Paths.DeviceDatabasePath, "SELECT COUNT(*) FROM ImageHashes WHERE Hash IS NOT NULL;"));
        Assert.Equal(1, _db.Scalar(_db.Paths.DeviceDatabasePath, $"SELECT COUNT(*) FROM ImageHashes WHERE Md5 = '{Md5('e')}' AND Hash IS NULL;"));
        Assert.Equal(0, _db.Scalar(_db.Paths.DeviceDatabasePath, $"SELECT COUNT(*) FROM ImageHashes WHERE Md5 IN ('{Md5('c')}', '{Md5('d')}');"));

        // the missing file is picked up once it is there
        Draw(Original(Md5('d')), 400, 300, 1);
        Assert.Equal(1, _similar.IndexMissing(_media, 100));
    }

    [Fact]
    public void A_post_that_is_only_a_sample_is_hashed_from_the_sample()
    {
        LocalPost(1, Md5('a'));
        var sample = MediaPaths.Sample(_media, Md5('a'));
        Draw(sample, 300, 225, 0); // no original and no preview on disk
        Assert.Equal(1, _similar.IndexMissing(_media, 100));

        var upload = Path.Combine(_media, "upload.png");
        Draw(upload, 2400, 1800, 0);
        Assert.Equal([1L], _similar.Find(ImageHash.Compute(upload)!.Value).Select(f => f.PostId).ToArray());
    }

    [Fact]
    public void Find_returns_the_posts_whose_own_file_looks_like_the_upload_nearest_first_and_ignores_extra_files()
    {
        LocalPost(1, Md5('a'));   // picture A
        LocalPost(2, Md5('b'));   // picture B
        LocalPost(3, Md5('c'));   // picture A again, smaller
        Draw(Original(Md5('a')), 400, 300, 0);
        Draw(Original(Md5('b')), 400, 300, 1);
        Draw(Original(Md5('c')), 200, 150, 0);
        // an extra file of post 2 that is picture A: post 2 is not a match through it (its own picture is B)
        Draw(Original(Md5('f')), 800, 600, 0);
        _db.Execute(_db.Paths.AppDatabasePath, $"INSERT INTO ExtraFiles (Md5, Ext, Width, Height, AddedAt) VALUES ('{Md5('f')}', 'png', 800, 600, '2026-01-01');");
        _db.Execute(_db.Paths.AppDatabasePath, $"INSERT INTO PostExtraFiles (PostId, Md5, Position) VALUES (2, '{Md5('f')}', 0);");
        _similar.IndexMissing(_media, 100);

        var upload = Path.Combine(_media, "upload.png");
        Draw(upload, 2400, 1800, 0);
        var found = _similar.Find(ImageHash.Compute(upload)!.Value);

        Assert.Equal([1L, 3L], found.Select(f => f.PostId).Order().ToArray());
        Assert.All(found, f => Assert.True(f.Distance <= ImageHash.DefaultMaxDistance));
        Assert.Equal(found.OrderBy(f => f.Distance).Select(f => f.PostId), found.Select(f => f.PostId));
    }

    [Fact]
    public void Find_leaves_out_far_pictures_the_excluded_md5_and_binned_posts()
    {
        LocalPost(1, Md5('a'));
        LocalPost(2, Md5('b'));
        LocalPost(3, Md5('c'));
        Draw(Original(Md5('a')), 400, 300, 0);
        Draw(Original(Md5('b')), 400, 300, 1);
        Draw(Original(Md5('c')), 400, 300, 0);
        _similar.IndexMissing(_media, 100);
        _db.Execute(_db.Paths.DeviceDatabasePath, "UPDATE Posts SET SavedAt = NULL WHERE Id = 3;"); // binned after it was hashed

        var upload = Path.Combine(_media, "upload.png");
        Draw(upload, 400, 300, 0);
        var hash = ImageHash.Compute(upload)!.Value;

        Assert.Equal([1L], _similar.Find(hash).Select(f => f.PostId).ToArray());
        Assert.Empty(_similar.Find(hash, excludeMd5: Md5('A')));  // the excluded file is compared case-insensitively; post 3 is binned, so no match is left
    }
}
