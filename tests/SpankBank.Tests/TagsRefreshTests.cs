using SpankBank.Core.Models;
using SpankBank.Data.Import;
using SpankBank.Data.Matching;
using SpankBank.Data.Repositories;

namespace SpankBank.Tests;

/// <summary>
/// The export lists only tags that have live posts. A tag it stops listing keeps its row (name and category, no live posts), because
/// posts the catalog retains after the site expunged them still carry it: their sidebar needs its category and a wildcard watch needs its name.
/// </summary>
public class TagsRefreshTests : IDisposable
{
    private readonly TempDatabases _db = new();
    private readonly string _csvFolder = Path.Combine(Path.GetTempPath(), "spankbank-csv-" + Guid.NewGuid().ToString("N"));
    private readonly E621ExportImportService _importer;

    public TagsRefreshTests()
    {
        Directory.CreateDirectory(_csvFolder);
        _importer = new E621ExportImportService(_db.Paths.ServerDatabasePath, _db.Paths.AppDatabasePath);
    }

    public void Dispose()
    {
        _db.Dispose();
        try { Directory.Delete(_csvFolder, recursive: true); } catch (IOException) { }
    }

    private async Task Import(params string[] rows)
    {
        var path = Path.Combine(_csvFolder, Guid.NewGuid().ToString("N") + ".csv");
        File.WriteAllLines(path, new[] { "id,name,category,post_count" }.Concat(rows));
        var result = await _importer.ImportTagsAsync(path);
        Assert.True(result.History.Succeeded, result.History.ErrorMessage);
    }

    private string Row(string name) => _db.Text(_db.Paths.ServerDatabasePath, $"SELECT Category || ',' || PostCount FROM Tags WHERE Name = '{name}';") ?? "none";

    [Fact]
    public async Task A_tag_the_export_stops_listing_keeps_its_category_with_no_live_posts()
    {
        await Import("1,gone_artist,1,5", "2,common,0,900");
        await Import("2,common,0,950");

        Assert.Equal("1,0", Row("gone_artist"));
        Assert.Equal("0,950", Row("common"));
    }

    [Fact]
    public async Task A_tag_that_comes_back_or_changes_is_updated_without_clashing_on_its_name()
    {
        await Import("1,gone_artist,1,5", "2,old_name,0,9");
        await Import("3,gone_artist,1,2", "2,new_name,0,9"); // the name was taken by a new tag id; the other tag was renamed

        Assert.Equal("1,2", Row("gone_artist"));
        Assert.Equal("0,9", Row("new_name"));
        Assert.Equal("none", Row("old_name"));
        Assert.Equal(2, _db.Scalar(_db.Paths.ServerDatabasePath, "SELECT COUNT(*) FROM Tags;"));
    }

    [Fact]
    public async Task Tag_info_for_a_retained_tag_has_its_category_and_the_lists_leave_it_out()
    {
        await Import("1,gone_artist,1,5");
        await Import("2,other,0,3");

        var info = new TagsRepository(_db.Paths.ServerDatabasePath).GetTagInfo(["gone_artist"]);
        Assert.Equal(1, info.Single().Category);
        Assert.Equal(0, info.Single().PostCount);
        Assert.Empty(new TagsRepository(_db.Paths.ServerDatabasePath).Autocomplete("gone"));
        Assert.Equal(1, new TagsRepository(_db.Paths.ServerDatabasePath).CountTags());
    }

    [Fact]
    public async Task A_wildcard_watch_still_matches_a_retained_post_whose_tag_the_export_no_longer_lists()
    {
        await Import("1,spot_(gone),1,1");
        await Import("2,other,0,3"); // spot_(gone) lost its last live post
        _db.Execute(_db.Paths.ServerDatabasePath, """
            INSERT INTO Posts (Id, CreatedAt, UpdatedAt, TagString, Rating) VALUES
                (1, '2024-01-01', '2024-01-01', 'spot_(gone) canine', 0),
                (2, '2024-01-01', '2024-01-01', 'other', 0);
            """);
        var watches = new WatchesRepository(_db.Paths.AppDatabasePath, _db.Paths.ServerDatabasePath);
        var watch = watches.Add(WatchedItemType.Search, "spot_*", "spot_*")!.Value;

        new WatchMatcher(_db.Paths).Run(all: true);

        Assert.Equal(1, _db.Scalar(_db.Paths.AppDatabasePath, $"SELECT COUNT(*) FROM WatchMatches WHERE WatchedItemId = {watch} AND PostId = 1;"));
        Assert.Equal(0, _db.Scalar(_db.Paths.AppDatabasePath, $"SELECT COUNT(*) FROM WatchMatches WHERE WatchedItemId = {watch} AND PostId = 2;"));
    }
}
