using Microsoft.Data.Sqlite;
using SpankBank.Data;
using SpankBank.Data.Downloads;
using SpankBank.Data.Repositories;

namespace SpankBank.Tests;

public class LocalCatalogSyncTests : IDisposable
{
    private readonly TempDatabases _db = new();

    public void Dispose() => _db.Dispose();

    private void Post(int id, string? catalogTags, string? localTags)
    {
        if (catalogTags is not null)
            _db.Execute(_db.Paths.ServerDatabasePath, $"INSERT INTO Posts (Id, CreatedAt, UpdatedAt, Md5, FileExt, TagString) VALUES ({id}, '2024-01-01', '2024-01-01', '{id:D32}', 'png', '{catalogTags}');");
        _db.Execute(_db.Paths.DeviceDatabasePath, $"INSERT INTO Posts (Id, CreatedAt, UpdatedAt, Md5, FileExt, TagString, SavedAt, Status) VALUES ({id}, '2024-01-01', '2024-01-01', '{id:D32}', 'png', {(localTags is null ? "NULL" : $"'{localTags}'")}, '2026-01-01T00:00:00+00:00', 1);");
    }

    private string? LocalTags(int id)
    {
        using var connection = new SqliteConnection($"Data Source={_db.Paths.DeviceDatabasePath};Pooling=False");
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT TagString FROM Posts WHERE Id = {id};";
        return cmd.ExecuteScalar() as string;
    }

    [Fact]
    public void Copies_changed_catalog_tags_onto_local_posts_and_leaves_the_rest()
    {
        Post(1, "fox perissodactyl", "fox carnivoran"); // implications changed
        Post(2, "wolf", "wolf");                         // same
        Post(3, "otter", null);                          // never had a local copy
        Post(4, null, "only_local");                     // not in the catalog

        Assert.Equal(2, new LocalCatalogSync(_db.Paths).Run().Tags);

        Assert.Equal("fox perissodactyl", LocalTags(1));
        Assert.Equal("wolf", LocalTags(2));
        Assert.Equal("otter", LocalTags(3));
        Assert.Equal("only_local", LocalTags(4));
        Assert.Equal(0, new LocalCatalogSync(_db.Paths).Run().Tags);
    }

    [Fact]
    public void Records_when_tags_changed_so_the_web_rebuilds_its_counts()
    {
        var settings = new SettingsRepository(_db.Paths.AppDatabasePath);
        Post(1, "fox", "fox");
        new LocalCatalogSync(_db.Paths).Run();
        Assert.Null(settings.Get(WorkerSettingsKeys.LocalTagsSyncedAt));

        _db.Execute(_db.Paths.ServerDatabasePath, "UPDATE Posts SET TagString = 'fox male' WHERE Id = 1;");
        new LocalCatalogSync(_db.Paths).Run();
        Assert.NotNull(settings.Get(WorkerSettingsKeys.LocalTagsSyncedAt));
    }

    [Fact]
    public void Copies_favorite_counts_and_deleted_flags_and_search_uses_them()
    {
        Post(1, "fox", "fox");
        Post(2, "fox", "fox");
        Post(3, "fox", "fox");
        _db.Execute(_db.Paths.ServerDatabasePath, "UPDATE Posts SET FavCount = 50, IsDeleted = 1 WHERE Id = 1; UPDATE Posts SET FavCount = 7 WHERE Id = 2;");
        var search = new DownloadedPostSearch(_db.Paths);

        var result = new LocalCatalogSync(_db.Paths).Run();
        Assert.Equal(0, result.Tags);
        Assert.Equal(2, result.Counters);
        Assert.Equal([1L, 2L, 3L], search.Search("order:favcount", 1, 10).Items.Select(i => i.Id).ToArray());
        Assert.Equal([2L, 3L], search.Search("status:active order:favcount", 1, 10).Items.Select(i => i.Id).ToArray());
        Assert.Equal([1L], search.Search("favcount:>10", 1, 10).Items.Select(i => i.Id).ToArray());
        Assert.Equal([1L], search.Search("status:deleted", 1, 10).Items.Select(i => i.Id).ToArray());
    }

    [Fact]
    public void Search_matches_the_local_copy_and_keeps_order_and_total()
    {
        Post(1, "fox", "fox");
        Post(2, "fox wolf", "fox wolf");
        Post(3, "wolf", "wolf");
        var search = new DownloadedPostSearch(_db.Paths);

        var page = search.Search("fox", 1, 10);
        Assert.Equal(2, page.Total);
        Assert.Equal([2L, 1L], page.Items.Select(i => i.Id).ToArray());

        var second = search.Search("fox limit:1", 2, 10);
        Assert.Equal(2, second.Total);
        Assert.Equal([1L], second.Items.Select(i => i.Id).ToArray());
    }
}

public class ExpungedPostTests : IDisposable
{
    private readonly TempDatabases _db = new();

    public void Dispose() => _db.Dispose();

    private void Local(int id) => _db.Execute(_db.Paths.DeviceDatabasePath,
        $"INSERT INTO Posts (Id, CreatedAt, UpdatedAt, Md5, FileExt, TagString, SavedAt, Status) VALUES ({id}, '2024-01-01', '2024-01-01', '{id:D32}', 'png', 'fox', '2026-01-01T00:00:00+00:00', 1);");

    private void Catalog(int id, int deleted = 0) => _db.Execute(_db.Paths.ServerDatabasePath,
        $"INSERT INTO Posts (Id, CreatedAt, UpdatedAt, Md5, FileExt, TagString, IsDeleted) VALUES ({id}, '2024-01-01', '2024-01-01', '{id:D32}', 'png', 'fox', {deleted});");

    private string[] Search(string text) => new DownloadedPostSearch(_db.Paths).Search(text, 1, 50).Items.Select(i => i.Id.ToString()).ToArray();

    /// <summary>What the posts import does for a saved post the export no longer lists: keeps its row and lists its id.</summary>
    private void NotInExport(int id) => _db.Execute(_db.Paths.ServerDatabasePath, $"INSERT OR IGNORE INTO PostsNotInExport (Id) VALUES ({id});");

    [Fact]
    public void A_post_the_export_no_longer_lists_is_marked_but_a_deleted_one_is_not()
    {
        Local(1); Local(2); Local(3);
        Catalog(1); Catalog(2, deleted: 1); Catalog(3); NotInExport(3); // 2 is deleted on the site but still listed

        var result = new LocalCatalogSync(_db.Paths).Run();

        Assert.Equal(1, result.Expunged);
        Assert.Equal(["3"], Search("expunged:true"));
        Assert.Equal(["1", "2"], Search("expunged:false").Order().ToArray());
        Assert.Equal(0, new LocalCatalogSync(_db.Paths).Run().Expunged); // already marked: not counted again
    }

    [Fact]
    public void Nothing_is_marked_before_an_import_has_listed_any()
    {
        Local(1); Catalog(1);
        Assert.Equal(0, new LocalCatalogSync(_db.Paths).Run().Expunged);
        Assert.Empty(Search("expunged:true"));
    }

    [Fact]
    public void A_marked_post_without_a_catalog_row_keeps_its_mark_until_the_next_import()
    {
        Local(1);
        _db.Execute(_db.Paths.DeviceDatabasePath, "UPDATE Posts SET ExpungedAt = '2026-12-01T00:00:00+00:00' WHERE Id = 1;");
        new LocalCatalogSync(_db.Paths).Run();
        Assert.Equal(["1"], Search("expunged:true"));
    }

    [Fact]
    public void A_post_that_is_listed_again_loses_the_mark_and_a_flood_of_missing_posts_is_not_believed()
    {
        Local(1); Catalog(1); NotInExport(1);
        new LocalCatalogSync(_db.Paths).Run();
        Assert.Equal(["1"], Search("expunged:true"));

        _db.Execute(_db.Paths.ServerDatabasePath, "DELETE FROM PostsNotInExport;"); // the next import lists it
        new LocalCatalogSync(_db.Paths).Run();
        Assert.Empty(Search("expunged:true"));

        for (var id = 100; id < 100 + LocalCatalogSync.MaxNewExpunged + 1; id++) { Local(id); Catalog(id); NotInExport(id); }
        var flood = new LocalCatalogSync(_db.Paths).Run();
        Assert.Equal(0, flood.Expunged);
        Assert.Equal(LocalCatalogSync.MaxNewExpunged + 1, flood.ExpungedSkipped);
        Assert.Empty(Search("expunged:true"));
        Assert.Equal("1001", Held()); // the Status page says so
    }

    private string? Held() => new SpankBank.Data.Repositories.SettingsRepository(_db.Paths.AppDatabasePath).Get(SpankBank.Data.WorkerSettingsKeys.ExpungedHeldBack);

    [Fact]
    public void A_held_back_flood_is_marked_once_it_is_accepted_and_the_choice_is_spent()
    {
        var settings = new SpankBank.Data.Repositories.SettingsRepository(_db.Paths.AppDatabasePath);
        var count = LocalCatalogSync.MaxNewExpunged + 5;
        for (var id = 100; id < 100 + count; id++) { Local(id); Catalog(id); NotInExport(id); }
        Assert.Equal(count, new LocalCatalogSync(_db.Paths).Run().ExpungedSkipped);

        settings.Set(SpankBank.Data.Import.ImportSettingsKeys.AcceptNextExpunged, "true");
        var accepted = new LocalCatalogSync(_db.Paths).Run();

        Assert.Equal(count, accepted.Expunged);
        Assert.Equal(0, accepted.ExpungedSkipped);
        Assert.Equal("0", Held());
        Assert.Equal("false", settings.Get(SpankBank.Data.Import.ImportSettingsKeys.AcceptNextExpunged));

        // A second flood is held back again: the acceptance was for one run.
        for (var id = 5000; id < 5000 + count; id++) { Local(id); Catalog(id); NotInExport(id); }
        Assert.Equal(count, new LocalCatalogSync(_db.Paths).Run().ExpungedSkipped);
    }

    [Fact]
    public void A_complete_export_afterwards_clears_what_was_held_back()
    {
        for (var id = 100; id < 100 + LocalCatalogSync.MaxNewExpunged + 1; id++) { Local(id); Catalog(id); NotInExport(id); }
        new LocalCatalogSync(_db.Paths).Run();
        Assert.Equal("1001", Held());

        _db.Execute(_db.Paths.ServerDatabasePath, "DELETE FROM PostsNotInExport;"); // the next, complete export lists them all
        new LocalCatalogSync(_db.Paths).Run();

        Assert.Equal("0", Held());
        Assert.Empty(Search("expunged:true"));
    }
}

public class ExpungedBadgeTests : IDisposable
{
    private readonly TempDatabases _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public void The_listing_tells_which_posts_are_expunged()
    {
        _db.Execute(_db.Paths.ServerDatabasePath, "INSERT INTO Posts (Id, CreatedAt, UpdatedAt, Md5, FileExt, TagString) VALUES (1, '2024-01-01', '2024-01-01', '00000000000000000000000000000001', 'png', 'fox'), (2, '2024-01-01', '2024-01-01', '00000000000000000000000000000002', 'png', 'fox'); INSERT INTO PostsNotInExport (Id) VALUES (2);");
        foreach (var id in new[] { 1, 2 })
            _db.Execute(_db.Paths.DeviceDatabasePath, $"INSERT INTO Posts (Id, CreatedAt, UpdatedAt, Md5, FileExt, TagString, SavedAt, Status) VALUES ({id}, '2024-01-01', '2024-01-01', '{id:D32}', 'png', 'fox', '2026-01-01T00:00:00+00:00', 1);");
        new LocalCatalogSync(_db.Paths).Run();

        var items = new DownloadedPostSearch(_db.Paths).Search("", 1, 10).Items.ToDictionary(i => i.Id);

        Assert.False(items[1].IsExpunged);
        Assert.True(items[2].IsExpunged);
    }
}
