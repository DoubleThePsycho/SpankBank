using SpankBank.Data.Downloads;

namespace SpankBank.Tests;

public class ReplacementFilesTests : IDisposable
{
    private readonly TempDatabases _db = new();
    private readonly ReplacementFiles _replacements;

    public ReplacementFilesTests() => _replacements = new ReplacementFiles(_db.Paths);

    public void Dispose() => _db.Dispose();

    private void Post(long id, string localMd5, string catalogMd5, bool deleted = false, bool local = true)
    {
        _db.Execute(_db.Paths.ServerDatabasePath,
            $"INSERT INTO Posts (Id, CreatedAt, UpdatedAt, Md5, FileExt, IsDeleted, ImageWidth, ImageHeight, FileSize) VALUES ({id}, '2024-01-01', '2024-01-01', '{catalogMd5}', 'png', {(deleted ? 1 : 0)}, 30, 20, 99);");
        _db.Execute(_db.Paths.DeviceDatabasePath,
            $"INSERT INTO Posts (Id, CreatedAt, UpdatedAt, Md5, FileExt, SavedAt, Status) VALUES ({id}, '2024-01-01', '2024-01-01', '{localMd5}', 'png', {(local ? "'2026-01-01T00:00:00+00:00'" : "NULL")}, 1);");
    }

    private static string Md5(char c) => new(c, 32);

    [Fact]
    public void Only_local_posts_whose_catalog_md5_is_not_their_file_are_drifted()
    {
        Post(1, Md5('a'), Md5('a'));            // unchanged
        Post(2, Md5('b'), Md5('B'));            // the same md5 in another case
        Post(3, Md5('c'), Md5('d'));            // replaced
        Post(4, Md5('e'), Md5('f'), deleted: true); // deleted on the site: nothing to fetch
        Post(5, Md5('1'), Md5('2'), local: false);  // not downloaded (or binned)

        var drifted = Assert.Single(_replacements.FindDrifted());
        Assert.Equal((3L, Md5('d'), "png", 30, 20, 99L), (drifted.PostId, drifted.Md5, drifted.Ext, drifted.Width, drifted.Height, drifted.FileSize));
    }

    [Fact]
    public void An_expunged_post_is_not_looked_for_a_replacement()
    {
        Post(3, Md5('c'), Md5('d'));   // replaced on the site ...
        Post(4, Md5('e'), Md5('f'));   // ... and one the site then expunged
        _db.Execute(_db.Paths.ServerDatabasePath, "INSERT INTO PostsNotInExport (Id) VALUES (4);");

        Assert.Equal([3L], _replacements.FindDrifted().Select(p => p.PostId).ToArray());
    }

    [Fact]
    public async Task A_fetched_file_is_recorded_as_an_extra_file_of_the_post_and_not_looked_for_again()
    {
        Post(3, Md5('c'), Md5('d'));
        var fetched = new List<string>();

        var recorded = await _replacements.SyncAsync((post, _) =>
        {
            fetched.Add(post.Md5);
            return Task.FromResult(new FetchOutcome(FetchResult.Downloaded, "ok"));
        }, CancellationToken.None);

        Assert.Equal(1, recorded);
        Assert.Equal([Md5('d')], fetched);
        var file = Assert.Single(new ExtraFilesStore(_db.Paths).GetForPost(3));
        Assert.Equal((Md5('d'), "png", 30, 20, 99L, ReplacementFiles.Label), (file.Md5, file.Ext, file.Width, file.Height, file.FileSize, file.Label));
        Assert.Empty(_replacements.FindDrifted());
    }

    [Theory]
    [InlineData(FetchResult.NotAvailable)]
    [InlineData(FetchResult.Failed)]
    public async Task A_file_that_cannot_be_fetched_waits_before_the_next_try(FetchResult result)
    {
        Post(3, Md5('c'), Md5('d'));

        Assert.Equal(0, await _replacements.SyncAsync((_, _) => Task.FromResult(new FetchOutcome(result, "no")), CancellationToken.None));

        Assert.Empty(_replacements.FindDrifted());
        Assert.Empty(new ExtraFilesStore(_db.Paths).GetForPost(3));

        _db.Execute(_db.Paths.AppDatabasePath, "UPDATE ReplacementMisses SET RetryAt = '2020-01-01T00:00:00+00:00';");
        Assert.Single(_replacements.FindDrifted());
    }

    [Fact]
    public async Task A_slow_down_request_stops_the_run()
    {
        Post(3, Md5('c'), Md5('d'));
        Post(4, Md5('e'), Md5('f'));
        var calls = 0;

        await _replacements.SyncAsync((_, _) => { calls++; return Task.FromResult(new FetchOutcome(FetchResult.Deferred, "later")); }, CancellationToken.None);

        Assert.Equal(1, calls);
        Assert.Equal(2, _replacements.FindDrifted().Count); // nothing was marked as missed
    }

    [Fact]
    public async Task A_new_replacement_of_a_post_is_recorded_next_to_the_earlier_one()
    {
        Post(3, Md5('c'), Md5('d'));
        await _replacements.SyncAsync((_, _) => Task.FromResult(new FetchOutcome(FetchResult.Downloaded, "ok")), CancellationToken.None);

        _db.Execute(_db.Paths.ServerDatabasePath, $"UPDATE Posts SET Md5 = '{Md5('x')}' WHERE Id = 3;"); // replaced again
        await _replacements.SyncAsync((_, _) => Task.FromResult(new FetchOutcome(FetchResult.Downloaded, "ok")), CancellationToken.None);

        Assert.Equal([Md5('d'), Md5('x')], new ExtraFilesStore(_db.Paths).GetForPost(3).Select(f => f.Md5).ToArray());
    }
}
