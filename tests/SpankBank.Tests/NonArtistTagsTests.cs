using SpankBank.Core.Models;
using SpankBank.Data.Repositories;

namespace SpankBank.Tests;

public class NonArtistTagsTests : IDisposable
{
    private readonly TempDatabases _db = new();
    private readonly WatchesRepository _watches;

    public NonArtistTagsTests()
    {
        _watches = new WatchesRepository(_db.Paths.AppDatabasePath, _db.Paths.ServerDatabasePath);
        _db.Execute(_db.Paths.ServerDatabasePath, """
            INSERT INTO Tags (Id, Name, Category, PostCount) VALUES
                (1, 'unknown_artist', 1, 58000), (2, 'sound_warning', 1, 22000), (3, 'third-party_edit', 1, 32000),
                (4, 'anonymous_artist', 1, 11000), (5, 'conditional_dnp', 1, 160000), (6, 'unknown_colorist', 0, 70),
                (7, 'unknownartist_real', 1, 40), (8, 'loimu', 1, 500);
            INSERT INTO TagAliases (Id, AntecedentName, ConsequentName, Status) VALUES (1, 'anon', 'anonymous_artist', 'active');
            """);
    }

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData("unknown_artist")]
    [InlineData("Sound Warning")]
    [InlineData("third-party_edit")]
    [InlineData("ANONYMOUS_ARTIST")]
    [InlineData("conditional_dnp")]
    public void Marker_tags_are_not_artists(string name)
    {
        Assert.True(NonArtistTags.Contains(name));
        Assert.False(_watches.IsArtistTag(WatchesRepository.Normalize(name)));
    }

    [Fact] public void Real_artists_are_unaffected() { Assert.False(NonArtistTags.Contains("loimu")); Assert.True(_watches.IsArtistTag("loimu")); Assert.True(_watches.IsArtistTag("unknownartist_real")); }

    [Fact]
    public void The_artist_autocomplete_leaves_markers_out_even_through_an_alias()
    {
        var tags = new TagsRepository(_db.Paths.ServerDatabasePath);
        Assert.Equal(["unknownartist_real"], tags.Autocomplete("unknown", category: 1).Select(t => t.Name));
        Assert.Empty(tags.Autocomplete("anon", category: 1));
        Assert.Contains(tags.Autocomplete("unknown", category: null), t => t.Name == "unknown_artist"); // the general tag search still finds it
    }

    [Fact]
    public void Bulk_add_lists_markers_as_unrecognized_and_never_suggests_them()
    {
        var result = ArtistBulkAdd.Run(_watches, "unknown_artist\nloimu\nunknown_art");

        Assert.Equal(["loimu"], result.Added);
        Assert.Equal(["unknown_artist", "unknown_art"], result.Unrecognized.Select(u => u.Input));
        Assert.DoesNotContain("unknown_artist", result.Unrecognized.SelectMany(u => u.Suggestions));
    }

    [Fact]
    public void Existing_watches_on_markers_are_removed_with_their_matches()
    {
        var bad = _watches.Add(WatchedItemType.Artist, "unknown_artist", "unknown_artist")!.Value;
        var good = _watches.Add(WatchedItemType.Artist, "loimu", "loimu")!.Value;
        _db.Execute(_db.Paths.AppDatabasePath, $"INSERT INTO WatchMatches (WatchedItemId, PostId) VALUES ({bad}, 1), ({good}, 2);");

        Assert.Equal(["unknown_artist"], _watches.RemoveNonArtistWatches());
        Assert.Equal(0, _db.Scalar(_db.Paths.AppDatabasePath, $"SELECT COUNT(*) FROM WatchedItems WHERE Id = {bad};"));
        Assert.Equal(0, _db.Scalar(_db.Paths.AppDatabasePath, $"SELECT COUNT(*) FROM WatchMatches WHERE WatchedItemId = {bad};"));
        Assert.Equal(1, _db.Scalar(_db.Paths.AppDatabasePath, $"SELECT COUNT(*) FROM WatchedItems WHERE Id = {good};"));
        Assert.Empty(_watches.RemoveNonArtistWatches()); // nothing left to remove
    }
}

public class LocalOnlyTagsTests
{
    private static readonly Dictionary<string, int> Local = new() { ["piporete"] = 442, ["pipe_dream"] = 3, ["fox"] = 900, ["gone_general"] = 5 };
    private static ISet<string> InCatalog(IReadOnlyCollection<string> names) => names.Where(n => n == "pipe_dream" || n == "fox").ToHashSet();
    private static readonly HashSet<string> Artists = new(StringComparer.OrdinalIgnoreCase) { "piporete" };

    [Fact]
    public void Offers_a_local_tag_the_catalog_lacks_and_skips_those_it_has()
    {
        var found = LocalOnlyTags.Find("pip", null, 20, Local, InCatalog, Artists);
        Assert.Equal(["piporete"], found.Select(t => t.Name));
        Assert.Equal(1, found[0].Category); // a watched artist
        Assert.Equal(0, found[0].PostCount);
    }

    [Fact]
    public void Respects_the_category_and_the_room_left()
    {
        Assert.Empty(LocalOnlyTags.Find("pip", 4, 20, Local, InCatalog, Artists));
        Assert.Equal(["piporete"], LocalOnlyTags.Find("pip", 1, 20, Local, InCatalog, Artists).Select(t => t.Name));
        Assert.Empty(LocalOnlyTags.Find("pip", null, 0, Local, InCatalog, Artists));
        Assert.Equal(["gone_general"], LocalOnlyTags.Find("gone", 0, 20, Local, InCatalog, Artists).Select(t => t.Name));
    }

    [Fact]
    public void Wildcards_work_like_the_catalog_search()
    {
        Assert.Equal(["piporete"], LocalOnlyTags.Find("*orete", null, 20, Local, InCatalog, Artists).Select(t => t.Name));
        Assert.Equal(["piporete"], LocalOnlyTags.Find("p*e", null, 20, Local, InCatalog, Artists).Select(t => t.Name));
    }
}
