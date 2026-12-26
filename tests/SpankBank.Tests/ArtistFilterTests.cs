using SpankBank.Core.Models;
using SpankBank.Data.Matching;
using SpankBank.Data.Repositories;

namespace SpankBank.Tests;

public class ArtistFilterTests : IDisposable
{
    private readonly TempDatabases _db = new();
    private readonly WatchesRepository _watches;
    private readonly long _alpha;

    public ArtistFilterTests()
    {
        _watches = new WatchesRepository(_db.Paths.AppDatabasePath, _db.Paths.ServerDatabasePath);
        _db.Execute(_db.Paths.ServerDatabasePath, """
            INSERT INTO Tags (Id, Name, Category, PostCount) VALUES (1, 'alpha', 1, 6), (2, 'canine', 0, 3), (3, 'feline', 0, 3);
            INSERT INTO Posts (Id, CreatedAt, UpdatedAt, TagString, Rating) VALUES
                (1, '2024-01-01', '2024-01-01', 'alpha canine', 0),
                (2, '2024-01-01', '2024-01-01', 'alpha canine', 1),
                (3, '2024-01-01', '2024-01-01', 'alpha feline', 0),
                (4, '2024-01-01', '2024-01-01', 'alpha feline', 1),
                (5, '2024-01-01', '2024-01-01', 'alpha', 0),
                (6, '2024-01-01', '2024-01-01', 'beta canine', 0);
            """);
        _alpha = _watches.Add(WatchedItemType.Artist, "alpha", "alpha")!.Value;
    }

    public void Dispose() => _db.Dispose();

    private long[] Matched()
    {
        new WatchMatcher(_db.Paths).Run(all: true);
        var ids = new List<long>();
        for (long i = 1; i <= 6; i++)
            if (_db.Scalar(_db.Paths.AppDatabasePath, $"SELECT COUNT(*) FROM WatchMatches WHERE WatchedItemId = {_alpha} AND PostId = {i};") > 0) ids.Add(i);
        return ids.ToArray();
    }

    [Fact]
    public void A_post_with_only_an_enabled_character_of_the_artist_matches()
    {
        _db.Execute(_db.Paths.ServerDatabasePath, """
            INSERT INTO Tags (Id, Name, Category, PostCount) VALUES (4, 'zed_(alpha)', 4, 2);
            INSERT INTO Posts (Id, CreatedAt, UpdatedAt, TagString, Rating) VALUES (7, '2024-01-01', '2024-01-01', 'zed_(alpha) feline', 0);
            """);
        _db.Execute(_db.Paths.AppDatabasePath, $"INSERT INTO WatchedArtistTags (WatchedItemId, Tag, Kind, IsManual, Enabled) VALUES ({_alpha}, 'zed_(alpha)', 1, 0, 1);");

        new WatchMatcher(_db.Paths).Run(all: true);
        Assert.Equal(1, _db.Scalar(_db.Paths.AppDatabasePath, $"SELECT COUNT(*) FROM WatchMatches WHERE WatchedItemId = {_alpha} AND PostId = 7;"));
    }

    [Fact]
    public void A_character_switched_on_during_a_scan_is_matched_by_the_next_pass()
    {
        _db.Execute(_db.Paths.ServerDatabasePath, """
            INSERT INTO Tags (Id, Name, Category, PostCount) VALUES (4, 'zed_(alpha)', 4, 2);
            INSERT INTO Posts (Id, CreatedAt, UpdatedAt, TagString, Rating) VALUES (7, '2024-01-01', '2024-01-01', 'zed_(alpha) feline', 0);
            """);
        _db.Execute(_db.Paths.AppDatabasePath, $"INSERT INTO WatchedArtistTags (WatchedItemId, Tag, Kind, IsManual, Enabled) VALUES ({_alpha}, 'zed_(alpha)', 1, 0, 0);");
        var row = _db.Scalar(_db.Paths.AppDatabasePath, $"SELECT Id FROM WatchedArtistTags WHERE WatchedItemId = {_alpha} AND Tag = 'zed_(alpha)';");

        // The matcher logs just before it scans: the user flips the character on at that moment.
        new WatchMatcher(_db.Paths, _ => _watches.SetArtistTagEnabled(row, true)).Run(all: false);
        Assert.Equal(1, new WatchMatcher(_db.Paths).CountChanged());

        new WatchMatcher(_db.Paths).Run(all: false);
        Assert.Equal(0, new WatchMatcher(_db.Paths).CountChanged());
        Assert.Equal(1, _db.Scalar(_db.Paths.AppDatabasePath, $"SELECT COUNT(*) FROM WatchMatches WHERE WatchedItemId = {_alpha} AND PostId = 7;"));
    }

    [Fact] public void Without_filters_every_post_of_the_artist_matches() => Assert.Equal([1L, 2L, 3L, 4L, 5L], Matched());

    [Fact]
    public void A_whitelist_line_is_one_expression_and_posts_need_one_of_them()
    {
        Assert.Null(_watches.SetFilters(_alpha, "rating:s canine\nfeline rating:q", ""));
        Assert.Equal([1L, 4L], Matched()); // 2 is canine but q, 3 is feline but s, 5 matches neither
    }

    [Fact]
    public void A_blacklist_line_rejects_a_post_when_the_whole_line_matches()
    {
        Assert.Null(_watches.SetFilters(_alpha, "", "rating:q canine"));
        Assert.Equal([1L, 3L, 4L, 5L], Matched()); // only post 2 is both q and canine
    }

    [Fact]
    public void Whitelist_and_blacklist_combine()
    {
        Assert.Null(_watches.SetFilters(_alpha, "canine\nfeline", "rating:q"));
        Assert.Equal([1L, 3L], Matched());
    }

    [Fact]
    public void Clearing_the_filters_brings_the_posts_back()
    {
        _watches.SetFilters(_alpha, "canine", "");
        Assert.Equal([1L, 2L], Matched());
        _watches.SetFilters(_alpha, "", "");
        Assert.Equal([1L, 2L, 3L, 4L, 5L], Matched());
    }

    [Fact]
    public void Saving_filters_flags_the_watch_for_matching_again()
    {
        _db.Execute(_db.Paths.AppDatabasePath, $"UPDATE WatchedItems SET LastCheckedAt = '2026-01-01' WHERE Id = {_alpha};");
        _watches.SetFilters(_alpha, "canine", "");
        Assert.Equal(1, new WatchMatcher(_db.Paths).CountChanged());
    }

    [Fact]
    public void Lines_are_cleaned_and_a_bad_line_rejects_the_whole_save()
    {
        Assert.Null(_watches.SetFilters(_alpha, "  rating:s   canine \n\n RATING:S canine\n", " feline "));
        var saved = _watches.GetArtist("alpha")!;
        Assert.Equal("rating:s canine", saved.Whitelist);
        Assert.Equal("feline", saved.Blacklist);

        Assert.NotNull(_watches.SetFilters(_alpha, "canine", "fav:true"));
        Assert.Equal("rating:s canine", _watches.GetArtist("alpha")!.Whitelist); // nothing changed
    }

    [Fact]
    public void A_new_artist_can_be_added_disabled_and_is_not_matched()
    {
        var gamma = _watches.Add(WatchedItemType.Artist, "gamma", "gamma", enabled: false)!.Value;
        Assert.False(_watches.GetArtist("gamma")!.Enabled);
        Assert.Equal(0, new WatchMatcher(_db.Paths).CountChanged() - 1 + 0 * gamma); // only alpha is waiting
    }
}

public class WatchAliasTests : IDisposable
{
    private readonly TempDatabases _db = new();
    private readonly WatchesRepository _watches;

    public WatchAliasTests() => _watches = new WatchesRepository(_db.Paths.AppDatabasePath, _db.Paths.ServerDatabasePath);

    public void Dispose() => _db.Dispose();

    [Fact]
    public void A_watch_keeps_matching_after_the_site_renames_the_tag()
    {
        // "olduser" was aliased to "newname": the posts carry the new name, and the old tag is gone from the tags list.
        _db.Execute(_db.Paths.ServerDatabasePath, """
            INSERT INTO Tags (Id, Name, Category, PostCount) VALUES (1, 'newname', 1, 2);
            INSERT INTO TagAliases (Id, AntecedentName, ConsequentName, CreatedAt, Status) VALUES (1, 'olduser', 'newname', '2026-11-15', 'active'), (2, 'gone', 'newname', '2026-11-15', 'deleted');
            INSERT INTO Posts (Id, CreatedAt, UpdatedAt, TagString, Rating) VALUES
                (1, '2024-01-01', '2024-01-01', 'newname canine', 0),
                (2, '2024-01-01', '2024-01-01', 'olduser canine', 0),
                (3, '2024-01-01', '2024-01-01', 'gone', 0),
                (4, '2024-01-01', '2024-01-01', 'other', 0);
            """);
        var watch = _watches.Add(WatchedItemType.Artist, "olduser", "olduser")!.Value;

        new WatchMatcher(_db.Paths).Run(all: true);

        var matched = new List<long>();
        for (long i = 1; i <= 4; i++)
            if (_db.Scalar(_db.Paths.AppDatabasePath, $"SELECT COUNT(*) FROM WatchMatches WHERE WatchedItemId = {watch} AND PostId = {i};") > 0) matched.Add(i);
        Assert.Equal([1L, 2L], matched); // both names; an alias that was removed does not count
    }

    [Theory]
    [InlineData("~aa ~bb", new long[] { 1, 2, 3 })]       // no status named: deleted posts count too
    [InlineData("~aa ~bb status:active", new long[] { 1, 3 })]
    [InlineData("aa status:deleted", new long[] { 2 })]
    public void A_search_watch_takes_deleted_posts_unless_it_names_a_status(string search, long[] expected)
    {
        _db.Execute(_db.Paths.ServerDatabasePath, """
            INSERT INTO Posts (Id, CreatedAt, UpdatedAt, TagString, Rating, IsDeleted) VALUES
                (1, '2024-01-01', '2024-01-01', 'aa', 0, 0),
                (2, '2024-01-01', '2024-01-01', 'aa', 0, 1),
                (3, '2024-01-01', '2024-01-01', 'bb', 0, 0),
                (4, '2024-01-01', '2024-01-01', 'cc', 0, 1);
            """);
        var watch = _watches.Add(WatchedItemType.Search, search, search)!.Value;

        new WatchMatcher(_db.Paths).Run(all: true);

        var matched = new List<long>();
        for (long i = 1; i <= 4; i++)
            if (_db.Scalar(_db.Paths.AppDatabasePath, $"SELECT COUNT(*) FROM WatchMatches WHERE WatchedItemId = {watch} AND PostId = {i};") > 0) matched.Add(i);
        Assert.Equal(expected, matched);
    }

    [Fact]
    public void Aliases_group_in_both_directions()
    {
        var groups = WatchMatcher.GroupAliases([("a", "b"), ("c", "b")]);
        Assert.Equal(["b"], groups["a"]);
        Assert.Equal(["a", "c"], groups["b"].Order());
    }
}
