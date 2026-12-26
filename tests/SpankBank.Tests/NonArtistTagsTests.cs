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
    // The catalog rows: two live tags, and a tag the export stopped listing (kept with no live posts, its category known).
    private static IReadOnlyList<TagInfo> InCatalog(IReadOnlyCollection<string> names) => new[]
    {
        new TagInfo("pipe_dream", 0, 500, 11), new TagInfo("fox", 5, 90_000, 12), new TagInfo("gone_general", 3, 0, 13),
    }.Where(t => names.Contains(t.Name)).ToList();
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
        Assert.Empty(LocalOnlyTags.Find("gone", 0, 20, Local, InCatalog, Artists));          // its kept row says species (3), not general
        Assert.Equal(["gone_general"], LocalOnlyTags.Find("gone", 3, 20, Local, InCatalog, Artists).Select(t => t.Name));
    }

    [Fact]
    public void A_kept_row_gives_the_real_category_and_id_and_a_missing_row_is_guessed()
    {
        var kept = LocalOnlyTags.Find("gone", null, 20, Local, InCatalog, Artists).Single();
        Assert.Equal((13L, 3, 0L), (kept.Id, kept.Category, kept.PostCount));
        Assert.Equal(0, LocalOnlyTags.Find("pip", 0, 20, Local, InCatalog, new HashSet<string>()).Single().Category); // not watched: general
    }

    [Fact]
    public void Wildcards_work_like_the_catalog_search()
    {
        Assert.Equal(["piporete"], LocalOnlyTags.Find("*orete", null, 20, Local, InCatalog, Artists).Select(t => t.Name));
        Assert.Equal(["piporete"], LocalOnlyTags.Find("p*e", null, 20, Local, InCatalog, Artists).Select(t => t.Name));
    }
}

/// <summary>The whole tag box path: the tag import keeps a tag the export stopped listing, the catalog search leaves it out, local posts bring it back.</summary>
public class LocalOnlyTagsPathTests : IDisposable
{
    private readonly TempDatabases _db = new();
    private readonly string _csvFolder = Path.Combine(Path.GetTempPath(), "spankbank-csv-" + Guid.NewGuid().ToString("N"));
    private readonly TagsRepository _tags;
    private readonly SpankBank.Data.Import.E621ExportImportService _importer;

    public LocalOnlyTagsPathTests()
    {
        Directory.CreateDirectory(_csvFolder);
        _tags = new TagsRepository(_db.Paths.ServerDatabasePath);
        _importer = new SpankBank.Data.Import.E621ExportImportService(_db.Paths.ServerDatabasePath, _db.Paths.AppDatabasePath);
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

    private static readonly IReadOnlyDictionary<string, int> Local = new Dictionary<string, int>
    {
        ["common_tag"] = 40, ["gone_artist"] = 7, ["gone_character"] = 2, ["unknown_artist"] = 1, ["never_listed"] = 3, ["old_watched"] = 4,
    };
    private static readonly ISet<string> Watched = new HashSet<string> { "old_watched" };

    private List<TagSuggestion> Box(string term, int? category = null) => LocalOnlyTags.Complete(_tags, term, category, Local, Watched).ToList();

    private async Task Seed()
    {
        // Day 1 lists the tags; day 2 no longer lists the artist, the character, the marker tag and a tag no local post carries.
        await Import("1,common_tag,0,900", "2,gone_artist,1,5", "3,gone_character,4,1", "4,unknown_artist,1,50", "5,unused_kept,1,2");
        await Import("1,common_tag,0,950");
    }

    [Fact]
    public async Task A_kept_tag_local_posts_carry_is_offered_with_its_real_category()
    {
        await Seed();

        var artist = Box("gone").Single(t => t.Name == "gone_artist");
        Assert.Equal((1, 0L, 2L), (artist.Category, artist.PostCount, artist.Id));
        Assert.Equal(4, Box("gone").Single(t => t.Name == "gone_character").Category);
        Assert.Equal(["gone_artist"], Box("gone", 1).Select(t => t.Name));
        Assert.Equal(["gone_character"], Box("gone", 4).Select(t => t.Name));
        Assert.Empty(Box("gone", 0));
    }

    [Fact]
    public async Task A_kept_tag_no_local_post_carries_is_not_offered_and_a_live_tag_is_listed_once()
    {
        await Seed();

        Assert.Empty(Box("unused"));
        Assert.Equal(["common_tag"], Box("com").Select(t => t.Name));
        Assert.Equal(950, Box("com").Single().PostCount); // from the catalog's own search, not a local-only entry
    }

    [Fact]
    public async Task The_artist_box_still_leaves_out_marker_tags_and_tags_without_a_row_are_guessed()
    {
        await Seed();

        Assert.Empty(Box("unknown_artist", 1));                                     // a kept marker tag with a local post
        Assert.Equal(0, Box("never_listed").Single().Category);                     // no row at all: general
        Assert.Equal(1, Box("old_watched").Single().Category);                      // no row, but a watched artist
    }

    // The posts search: only tags some local post carries.
    private List<TagSuggestion> LocalBox(string term, int? category = null, IReadOnlyDictionary<string, int>? local = null)
        => LocalOnlyTags.CompleteLocal(_tags, term, category, local ?? Local, Watched).ToList();

    [Fact]
    public async Task The_posts_search_offers_only_tags_local_posts_carry_and_the_catalog_box_still_offers_all()
    {
        await Seed();
        await Import("6,common_other,0,800", "7,common_empty,0,0", "1,common_tag,0,950");

        Assert.Equal(["common_other", "common_tag"], Box("common").Select(t => t.Name).Order());   // the other boxes: the whole catalog
        var local = LocalBox("common");
        Assert.Equal(["common_tag"], local.Select(t => t.Name));                                    // the posts search: what is on the device
        Assert.Equal(950, local.Single().PostCount);                                                // still with its online count
    }

    [Fact]
    public async Task The_posts_search_still_offers_kept_and_unlisted_tags_local_posts_carry_with_their_categories()
    {
        // Tags the export dropped (their posts may be expunged) keep being found: they have local posts, which is what counts.
        await Seed();

        var artist = LocalBox("gone").Single(t => t.Name == "gone_artist");
        Assert.Equal((1, 0L), (artist.Category, artist.PostCount));
        Assert.Equal(["gone_artist"], LocalBox("gone", 1).Select(t => t.Name));
        Assert.Equal(["gone_character"], LocalBox("gone", 4).Select(t => t.Name));
        Assert.Equal(0, LocalBox("never_listed").Single().Category);       // no row at all
        Assert.Empty(LocalBox("unused"));                                  // a kept row no local post carries
    }

    [Fact]
    public async Task The_posts_search_lists_the_tag_with_most_local_posts_first_and_follows_wildcards()
    {
        await Seed();
        await Import("8,wolf_pack,0,10", "9,wolf_den,0,5000", "10,wolf_solo,0,50");
        var counts = new Dictionary<string, int> { ["wolf_pack"] = 9, ["wolf_den"] = 2, ["wolf_solo"] = 30 };

        Assert.Equal(["wolf_solo", "wolf_pack", "wolf_den"], LocalBox("wolf", local: counts).Select(t => t.Name));  // not by online count
        Assert.Equal(["wolf_solo"], LocalBox("wolf_*o", local: counts).Select(t => t.Name));
        Assert.Equal(["wolf_pack"], LocalBox("wolf_*k", local: counts).Select(t => t.Name));
    }

    [Fact]
    public async Task The_posts_search_offers_an_alias_when_the_tag_it_stands_for_is_local()
    {
        await Seed();
        await Import("11,hound,0,300", "12,pup,0,200");
        _db.Execute(_db.Paths.ServerDatabasePath,
            "INSERT INTO TagAliases (Id, AntecedentName, ConsequentName, Status) VALUES (1, 'old_hound', 'hound', 'active'), (2, 'old_pup', 'pup', 'active');");
        var counts = new Dictionary<string, int> { ["hound"] = 4 };

        var offered = LocalBox("old_", local: counts);
        Assert.Equal(["hound"], offered.Select(t => t.Name));
        Assert.Equal("old_hound", offered.Single().AntecedentName);
    }
}
