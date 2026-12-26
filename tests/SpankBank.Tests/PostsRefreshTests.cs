using SpankBank.Data.Import;

namespace SpankBank.Tests;

/// <summary>The posts import updates the catalog in place and keeps the rows of posts saved on this device (see <c>RefreshPosts</c>).</summary>
public class PostsRefreshTests : IDisposable
{
    private const string Header = "id,uploader_id,created_at,md5,source,rating,image_width,image_height,tag_string,locked_tags,fav_count,"
        + "file_ext,parent_id,change_seq,approver_id,file_size,comment_count,description,duration,updated_at,is_deleted,is_pending,"
        + "is_flagged,score,up_score,down_score,is_rating_locked,is_status_locked,is_note_locked";

    private const int Total = 1000; // the guard only protects catalogs of this size or more
    private readonly TempDatabases _db = new();
    private readonly string _csvFolder = Path.Combine(Path.GetTempPath(), "spankbank-csv-" + Guid.NewGuid().ToString("N"));
    private readonly E621ExportImportService _importer;

    public PostsRefreshTests()
    {
        Directory.CreateDirectory(_csvFolder);
        _importer = new E621ExportImportService(_db.Paths.ServerDatabasePath, _db.Paths.AppDatabasePath, _db.Paths.DeviceDatabasePath);
        for (var i = 1; i <= Total; i++)
            _db.Execute(_db.Paths.ServerDatabasePath,
                $"INSERT INTO Posts (Id, CreatedAt, UpdatedAt, Md5, TagString, Score) VALUES ({i}, '2020-01-01', '2020-01-01', '{i:D32}', 'old', 1);");
    }

    public void Dispose()
    {
        _db.Dispose();
        try { Directory.Delete(_csvFolder, recursive: true); } catch (IOException) { }
    }

    private static string Row(long id, string tags = "old", int score = 1)
        => $"{id},1,2020-01-01 00:00:00.000000,{id:D32},,s,10,10,{tags},,0,png,,1,,100,0,,,2020-01-01 00:00:00.000000,f,f,f,{score},0,0,f,f,f";

    private string Csv(IEnumerable<string> rows)
    {
        var path = Path.Combine(_csvFolder, Guid.NewGuid().ToString("N") + ".csv");
        File.WriteAllLines(path, new[] { Header }.Concat(rows));
        return path;
    }

    private void Save(long id, string tags = "kept") => _db.Execute(_db.Paths.DeviceDatabasePath,
        $"INSERT INTO Posts (Id, CreatedAt, UpdatedAt, Md5, Rating, Score, ImageWidth, ImageHeight, FileSize, FileExt, TagString, SavedAt, Status) "
        + $"VALUES ({id}, '2019-01-01', '2019-01-02', '{id:D32}', 2, 7, 30, 40, 500, 'png', '{tags}', '2026-01-01T00:00:00+00:00', 1);");

    private long Server(string sql) => _db.Scalar(_db.Paths.ServerDatabasePath, sql);

    private async Task Import(IEnumerable<string> rows)
    {
        var result = await _importer.ImportPostsAsync(Csv(rows));
        Assert.True(result.History.Succeeded, result.History.ErrorMessage);
    }

    [Fact]
    public async Task Changed_rows_are_updated_and_new_ones_added()
    {
        await Import(Enumerable.Range(1, Total + 1).Select(i => i == 5 ? Row(i, "new", 9) : Row(i)));

        Assert.Equal(Total + 1, Server("SELECT COUNT(*) FROM Posts;"));
        Assert.Equal(1, Server("SELECT COUNT(*) FROM Posts WHERE Id = 5 AND TagString = 'new' AND Score = 9;"));
        Assert.Equal(Total, Server("SELECT COUNT(*) FROM Posts WHERE Id != 5 AND TagString = 'old';"));
    }

    [Fact]
    public async Task Only_rows_that_differ_from_the_export_are_written()
    {
        // The first import makes every row equal to the export (the seed rows differ in Md5 and others); then only one row changes.
        await Import(Enumerable.Range(1, Total).Select(i => Row(i)));
        _db.Execute(_db.Paths.ServerDatabasePath, "CREATE TABLE WriteLog (Id INTEGER);"
            + " CREATE TRIGGER LogUpdate AFTER UPDATE ON Posts BEGIN INSERT INTO WriteLog (Id) VALUES (new.Id); END;"
            + " CREATE TRIGGER LogInsert AFTER INSERT ON Posts BEGIN INSERT INTO WriteLog (Id) VALUES (new.Id); END;");

        await Import(Enumerable.Range(1, Total).Select(i => i == 2 ? Row(i, "changed") : Row(i)));

        Assert.Equal(1, Server("SELECT COUNT(*) FROM WriteLog;"));
        Assert.Equal(1, Server("SELECT COUNT(*) FROM WriteLog WHERE Id = 2;"));
    }

    private static string[] Range(int from, int to) => Enumerable.Range(from, to - from + 1).Select(i => i.ToString()).ToArray();

    [Fact]
    public async Task A_post_missing_from_the_export_is_kept_and_listed()
    {
        Save(995);
        await Import(Enumerable.Range(1, 990).Select(i => Row(i))); // 991..1000 are gone from the export

        Assert.Equal(10, Server("SELECT COUNT(*) FROM Posts WHERE Id BETWEEN 991 AND 1000 AND TagString = 'old';")); // kept as they were
        Assert.Equal(Range(991, 1000), Listed());
    }

    [Fact]
    public async Task A_returning_post_leaves_the_list_and_is_updated()
    {
        Save(995);
        await Import(Enumerable.Range(1, 990).Select(i => Row(i)));

        await Import(Enumerable.Range(1, 996).Select(i => i == 995 ? Row(i, "restored") : Row(i)));

        Assert.Equal(Range(997, 1000), Listed());
        Assert.Equal(1, Server("SELECT COUNT(*) FROM Posts WHERE Id = 995 AND TagString = 'restored';"));
    }

    /// <summary>The seed is only as big as the guard's minimum; the guard tests need a catalog of 3000.</summary>
    private void GrowTo3000()
        => _db.Execute(_db.Paths.ServerDatabasePath,
            "WITH RECURSIVE n(i) AS (SELECT 1001 UNION ALL SELECT i + 1 FROM n WHERE i < 3000) "
            + "INSERT INTO Posts (Id, CreatedAt, UpdatedAt, Md5, TagString, Score) SELECT i, '2020-01-01', '2020-01-01', printf('%032d', i), 'old', 1 FROM n;");

    [Fact]
    public async Task Several_small_drops_in_a_row_are_accepted_although_together_they_pass_the_limit()
    {
        GrowTo3000();
        // 3000 -> 2760 -> 2550 -> 2340 posts in the export: each drop is under 10 % of the export before it, together they are 22 %.
        await Import(Enumerable.Range(1, 2760).Select(i => Row(i)));
        await Import(Enumerable.Range(1, 2550).Select(i => Row(i)));
        await Import(Enumerable.Range(1, 2340).Select(i => Row(i)));

        Assert.Equal(3000, Server("SELECT COUNT(*) FROM Posts;"));
        Assert.Equal(Range(2341, 3000), Listed());
    }

    [Fact]
    public async Task A_truncated_export_is_still_refused_after_earlier_drops()
    {
        GrowTo3000();
        await Import(Enumerable.Range(1, 2760).Select(i => Row(i)));
        await Import(Enumerable.Range(1, 2550).Select(i => Row(i)));

        var result = await _importer.ImportPostsAsync(Csv(Enumerable.Range(1, 2200).Select(i => Row(i, "truncated")))); // 14 % under the last export

        Assert.False(result.History.Succeeded);
        Assert.Contains("previous export had 2,550", result.History.ErrorMessage);
        Assert.Equal(0, Server("SELECT COUNT(*) FROM Posts WHERE TagString = 'truncated';"));
        Assert.Equal(Range(2551, 3000), Listed());
    }

    [Fact]
    public async Task Returning_posts_count_towards_the_export_again()
    {
        GrowTo3000();
        await Import(Enumerable.Range(1, 2700).Select(i => Row(i)));
        await Import(Enumerable.Range(1, 3000).Select(i => Row(i))); // everything is listed again
        Assert.Empty(Listed());

        var result = await _importer.ImportPostsAsync(Csv(Enumerable.Range(1, 2500).Select(i => Row(i)))); // 17 % under the last export
        Assert.False(result.History.Succeeded);
    }

    [Fact]
    public async Task A_saved_post_without_a_catalog_row_gets_one_rebuilt_from_the_device_copy()
    {
        Save(5000, "from_device");
        await Import(Enumerable.Range(1, Total).Select(i => Row(i)));

        Assert.Equal(["5000"], Listed());
        Assert.Equal(1, Server("SELECT COUNT(*) FROM Posts WHERE Id = 5000 AND TagString = 'from_device' AND Rating = 2 AND Score = 7 AND ImageWidth = 30 AND Md5 = '" + 5000.ToString("D32") + "';"));
    }

    [Fact]
    public async Task A_refused_import_changes_nothing()
    {
        Save(995);
        var result = await _importer.ImportPostsAsync(Csv(Enumerable.Range(1, 5).Select(i => Row(i, "new"))));

        Assert.False(result.History.Succeeded);
        Assert.Equal(Total, Server("SELECT COUNT(*) FROM Posts;"));
        Assert.Equal(Total, Server("SELECT COUNT(*) FROM Posts WHERE TagString = 'old';"));
        Assert.Empty(Listed());
    }

    [Fact]
    public async Task Without_a_device_database_missing_posts_are_kept_too()
    {
        var plain = new E621ExportImportService(_db.Paths.ServerDatabasePath, _db.Paths.AppDatabasePath);
        var result = await plain.ImportPostsAsync(Csv(Enumerable.Range(1, 950).Select(i => Row(i))));

        Assert.True(result.History.Succeeded, result.History.ErrorMessage);
        Assert.Equal(Total, Server("SELECT COUNT(*) FROM Posts;"));
        Assert.Equal(Range(951, 1000), Listed());
    }

    private string[] Listed()
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_db.Paths.ServerDatabasePath};Pooling=False");
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT Id FROM PostsNotInExport ORDER BY Id;";
        using var reader = cmd.ExecuteReader();
        var ids = new List<string>();
        while (reader.Read()) ids.Add(reader.GetInt64(0).ToString());
        return ids.ToArray();
    }
}
