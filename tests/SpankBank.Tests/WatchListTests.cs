using SpankBank.Core.Models;
using SpankBank.Data.Repositories;

namespace SpankBank.Tests;

public class WatchListTests : IDisposable
{
    private readonly TempDatabases _db = new();
    private readonly WatchesRepository _watches;

    public WatchListTests()
    {
        _watches = new WatchesRepository(_db.Paths.AppDatabasePath, _db.Paths.ServerDatabasePath);
    }

    public void Dispose() => _db.Dispose();

    private void App(string sql) => _db.Execute(_db.Paths.AppDatabasePath, sql);
    private void Device(string sql) => _db.Execute(_db.Paths.DeviceDatabasePath, sql);
    private void Server(string sql) => _db.Execute(_db.Paths.ServerDatabasePath, sql);

    private long Artist(string name, int matchCount = 0)
    {
        var id = _watches.Add(WatchedItemType.Artist, name, name)!.Value;
        App($"UPDATE WatchedItems SET MatchCount = {matchCount}, LastCheckedAt = '2026-01-01' WHERE Id = {id};");
        return id;
    }

    private void Local(long post, int status) => Device($"INSERT INTO Posts (Id, CreatedAt, UpdatedAt, Md5, FileExt, SavedAt, Status) VALUES ({post}, '2024-01-01', '2024-01-01', 'm{post}', 'png', '2026-01-01', {status});");
    private void Match(long watch, params long[] posts) { foreach (var p in posts) App($"INSERT INTO WatchMatches (WatchedItemId, PostId) VALUES ({watch}, {p});"); }
    private void Failed(long post, string error) => App($"INSERT INTO DownloadAttempts (PostId, Attempts, LastAttemptAt, NextAttemptAt, LastError) VALUES ({post}, 1, '2026-01-01', '2026-02-01', '{error}');");

    private void Deleted(long post, string? kind, string reason = "Duplicate or inferior version of another post (post #1)")
    {
        Server($"INSERT INTO Posts (Id, CreatedAt, UpdatedAt, Md5, FileExt, IsDeleted) VALUES ({post}, '2024-01-01', '2024-01-01', 'd{post}', 'png', 1);");
        App($"INSERT INTO DeletionReasons (PostId, Reason, Kind, CheckedAt) VALUES ({post}, '{reason}', {(kind is null ? "NULL" : $"'{kind}'")}, '2026-01-01');");
    }

    [Fact]
    public void The_tags_of_a_missing_post_come_from_the_catalog()
    {
        Server("INSERT INTO Posts (Id, CreatedAt, UpdatedAt, Md5, FileExt, IsDeleted, TagString) VALUES (7, '2024-01-01', '2024-01-01', 'd7', 'png', 1, 'canine solo');");
        Assert.Equal("canine solo", _watches.GetCatalogTagString(7));
        Assert.Null(_watches.GetCatalogTagString(8));
    }

    [Fact]
    public void An_expunged_post_counts_as_lost_not_pending_and_is_still_listed_so_a_file_can_be_added_by_hand()
    {
        var a = Artist("alpha");
        Match(a, 1, 2, 3, 4);
        Server("INSERT INTO Posts (Id, CreatedAt, UpdatedAt, Md5, FileExt, IsDeleted) VALUES (1, '2024-01-01', '2024-01-01', 'd1', 'png', 0), (2, '2024-01-01', '2024-01-01', 'd2', 'png', 0), (3, '2024-01-01', '2024-01-01', 'd3', 'png', 0), (4, '2024-01-01', '2024-01-01', 'd4', 'png', 0);");
        Server("INSERT INTO PostsNotInExport (Id) VALUES (2), (3), (4);");
        Local(3, 2);                                              // an expunged post already here: downloaded/restored as before
        App("INSERT INTO DeletedPosts (PostId, DeletedAt, State, Reason) VALUES (4, '2026-01-01', 1, 'user');"); // an expunged one in the bin: left out

        Assert.Equal(new WatchPostStats(Downloaded: 0, Restored: 1, Lost: 1, Pending: 1, Unwanted: 0), _watches.GetPostStats(WatchedItemType.Artist)[a]);

        var missing = _watches.GetMissingPosts(a, 1, 50).Items.OrderBy(p => p.Id).ToList();
        Assert.Equal([1L, 2L], missing.Select(p => p.Id).ToArray());
        Assert.Equal([false, true], missing.Select(p => p.IsLost).ToArray());
        Assert.StartsWith("Expunged", missing[1].LastError);
    }

    [Fact]
    public void Posts_deleted_as_inferior_or_low_effort_are_unwanted_not_lost_or_pending()
    {
        var a = Artist("alpha");
        App("INSERT INTO Settings (Key, Value) VALUES ('Download.SkipInferiorDeleted', 'true');");
        Match(a, 1, 2, 3, 4, 5);
        Deleted(1, "inferior");                                   // never tried: would have been pending
        Deleted(2, "edit"); Failed(2, "Deleted on e621 and not found in the Wayback Machine."); // would have been lost
        Deleted(3, null, "Paysite content");                      // another reason: still pending
        Local(4, 1); Deleted(4, "inferior");                      // already here: counts as downloaded
        Server("INSERT INTO Posts (Id, CreatedAt, UpdatedAt, Md5, FileExt, IsDeleted) VALUES (5, '2024-01-01', '2024-01-01', 'd5', 'png', 0);"); // 5 is not deleted at all: pending

        var stats = _watches.GetPostStats(WatchedItemType.Artist)[a];
        Assert.Equal(new WatchPostStats(Downloaded: 1, Restored: 0, Lost: 0, Pending: 2, Unwanted: 2), stats);

        Assert.Equal([1L, 2L], _watches.GetMissingPosts(a, 1, 50, unwanted: true).Items.Select(p => p.Id).OrderBy(i => i));
        Assert.Equal([3L, 5L], _watches.GetMissingPosts(a, 1, 50).Items.Select(p => p.Id).OrderBy(i => i));
        Assert.Contains("inferior", _watches.GetMissingPosts(a, 1, 50, unwanted: true).Items.First(p => p.Id == 1).DeletionReason);
    }

    [Fact]
    public void Nothing_is_unwanted_while_the_skip_setting_is_off()
    {
        var a = Artist("alpha");
        Match(a, 1);
        Deleted(1, "inferior");

        Assert.Equal(new WatchPostStats(0, 0, 0, Pending: 1, Unwanted: 0), _watches.GetPostStats(WatchedItemType.Artist)[a]);
        Assert.Empty(_watches.GetMissingPosts(a, 1, 50, unwanted: true).Items);
    }

    [Fact]
    public void A_post_that_came_back_on_the_site_is_not_unwanted()
    {
        var a = Artist("alpha");
        App("INSERT INTO Settings (Key, Value) VALUES ('Download.SkipInferiorDeleted', 'true');");
        Match(a, 1);
        Deleted(1, "inferior");
        Server("UPDATE Posts SET IsDeleted = 0 WHERE Id = 1;");

        Assert.Equal(0, _watches.GetPostStats(WatchedItemType.Artist)[a].Unwanted);
        Assert.Equal(1, _watches.GetPostStats(WatchedItemType.Artist)[a].Pending);
    }

    [Fact]
    public void Stats_split_downloaded_restored_and_lost()
    {
        var a = Artist("alpha");
        Local(1, 1); Local(2, 1); Local(3, 2); Local(4, 3);   // 2 downloaded, original + sample restored
        Match(a, 1, 2, 3, 4, 5, 6, 7);
        Failed(5, "Deleted on e621 and not found in the Wayback Machine.");
        Failed(6, "The catalog has no file for this post.");
        Failed(7, "HTTP 503"); // a transient failure is not "lost": it is still pending

        var stats = _watches.GetPostStats(WatchedItemType.Artist)[a];
        Assert.Equal(new WatchPostStats(Downloaded: 2, Restored: 2, Lost: 2, Pending: 1), stats);
    }

    [Fact]
    public void Pending_leaves_out_blacklisted_binned_and_untouched_counts_as_pending()
    {
        var a = Artist("alpha");
        Match(a, 1, 2, 3, 4);
        App("INSERT INTO BlockedPosts (PostId) VALUES (2);");
        App("INSERT INTO DeletedPosts (PostId, DeletedAt, State, Reason) VALUES (3, '2026-01-01', 1, 'user');");

        // 1 and 4 were never tried; 2 is blacklisted and 3 is in the bin.
        Assert.Equal(2, _watches.GetPostStats(WatchedItemType.Artist)[a].Pending);
    }

    [Fact]
    public void A_post_matched_by_two_artists_counts_for_each_and_binned_posts_are_not_local()
    {
        var a = Artist("alpha"); var b = Artist("beta");
        Local(1, 1);
        Match(a, 1); Match(b, 1);
        var stats = _watches.GetPostStats(WatchedItemType.Artist);
        Assert.Equal(1, stats[a].Downloaded);
        Assert.Equal(1, stats[b].Downloaded);

        Device("UPDATE Posts SET SavedAt = NULL WHERE Id = 1;"); // hidden by the bin
        Assert.Equal(0, _watches.GetPostStats(WatchedItemType.Artist)[a].Downloaded);
    }

    [Fact]
    public void The_artist_page_sorts_by_status_and_by_unwanted_posts()
    {
        var a = Artist("alpha"); var b = Artist("bravo"); var c = Artist("charlie");
        App($"UPDATE WatchedItems SET Enabled = 0 WHERE Id = {b};");
        App("INSERT INTO Settings (Key, Value) VALUES ('Download.SkipInferiorDeleted', 'true');");
        Match(c, 1, 2); Match(a, 3);
        Deleted(1, "inferior"); Deleted(2, "edit"); Deleted(3, "inferior");

        Assert.Equal(["bravo", "alpha", "charlie"], Names(_watches.GetArtistPage("status", false, 1, 10)));
        Assert.Equal(["alpha", "charlie", "bravo"], Names(_watches.GetArtistPage("status", true, 1, 10)));
        Assert.Equal(["charlie", "alpha", "bravo"], Names(_watches.GetArtistPage("unwanted", true, 1, 10)));
    }

    [Fact]
    public void The_artist_page_sorts_by_any_column_and_pages()
    {
        var c = Artist("charlie", 5); var a = Artist("alpha", 50); var b = Artist("bravo", 20);
        Local(1, 1); Match(b, 1);

        Assert.Equal(["alpha", "bravo", "charlie"], Names(_watches.GetArtistPage(null, false, 1, 10)));
        Assert.Equal(["alpha", "bravo", "charlie"], Names(_watches.GetArtistPage("total", true, 1, 10)));
        Assert.Equal(["charlie", "alpha", "bravo"], Names(_watches.GetArtistPage("id", false, 1, 10)));
        Assert.Equal("bravo", Names(_watches.GetArtistPage("downloaded", true, 1, 10))[0]);

        var paged = _watches.GetArtistPage("name", false, 2, 2);
        Assert.Equal(["charlie"], Names(paged));
        Assert.Equal((3, 2, 2), (paged.Total, paged.LastPage, paged.Page));
    }

    private static string[] Names(WatchPage<ArtistListItem> page) => page.Items.Select(i => i.Entry.SourceValue).ToArray();

    private long Pool(long poolId, string name, string category, int pages, bool enabled = true, string? origin = null)
    {
        Server($"INSERT INTO Pools (Id, Name, CreatedAt, UpdatedAt, IsActive, Category, PostIds, PostCount) VALUES ({poolId}, '{name}', '2024-01-01', '2024-01-01', 1, '{category}', '', {pages});");
        var id = _watches.Add(WatchedItemType.Pool, poolId.ToString(), $"Pool #{poolId}", origin)!.Value;
        if (!enabled) App($"UPDATE WatchedItems SET Enabled = 0 WHERE Id = {id};");
        return id;
    }

    [Fact]
    public void The_pool_search_finds_pools_by_the_pages_this_device_lacks()
    {
        var whole = Pool(1, "Whole", "series", 2); var some = Pool(2, "Some", "series", 3); var none = Pool(3, "None_Yet", "series", 2); var stuck = Pool(4, "Stuck", "series", 3);
        Local(10, 1); Local(11, 1); Match(whole, 10, 11);                  // complete
        Local(12, 1); Match(some, 12, 13, 14);                              // 1 of 3 here
        Match(none, 15, 16);                                                // nothing here, both still to fetch
        Match(stuck, 17, 18, 19);                                           // nothing here: lost, lost, unwanted
        Failed(17, "Deleted on e621 and not found in the Wayback Machine."); Failed(18, "The catalog has no file for this post.");
        App("INSERT INTO Settings (Key, Value) VALUES ('Download.SkipInferiorDeleted', 'true');");
        Deleted(19, "inferior");

        string[] Ids(string pages) => _watches.GetPoolPage(null, false, 1, 50, false, pages: pages).Items.Select(i => i.Entry.SourceValue).OrderBy(i => i).ToArray();
        Assert.Equal(["2"], Ids("partial"));
        Assert.Equal(["3", "4"], Ids("none"));
        Assert.Equal(["4"], Ids("stuck"));
        Assert.Equal(["1", "2", "3", "4"], Ids(""));
        Assert.Equal(1, _watches.GetPoolPage(null, false, 1, 50, false, pages: "stuck").Total);
    }

    [Fact]
    public void Pools_default_to_the_highest_id_first_and_hide_disabled_ones()
    {
        Pool(5, "Old_Pool", "series", 3); Pool(90, "New_Pool", "collection", 7); Pool(40, "Off_Pool", "series", 1, enabled: false);

        Assert.Equal(["90", "5"], _watches.GetPoolPage(null, true, 1, 50, includeDisabled: false).Items.Select(i => i.Entry.SourceValue));
        Assert.Equal(["90", "40", "5"], _watches.GetPoolPage(null, true, 1, 50, includeDisabled: true).Items.Select(i => i.Entry.SourceValue));
        Assert.Equal(1, _watches.CountDisabledPools());
    }

    [Fact]
    public void Pools_carry_names_page_counts_and_local_counts_and_sort_on_them()
    {
        var p1 = Pool(1, "Zeta_Story", "series", 10); var p2 = Pool(2, "Alpha_Story", "series", 30);
        Local(100, 1); Local(101, 2); Match(p1, 100, 101, 102);

        var page = _watches.GetPoolPage("name", false, 1, 50, true);
        Assert.Equal(["Alpha Story", "Zeta Story"], page.Items.Select(i => i.Entry.DisplayName));
        Assert.Equal([30, 10], page.Items.Select(i => i.PagesInExport));
        Assert.Equal("1", _watches.GetPoolPage("pages", false, 1, 50, true).Items[0].Entry.SourceValue);
        var local = _watches.GetPoolPage("local", true, 1, 50, true).Items;
        Assert.Equal(2, local[0].Stats.Local); // Zeta: one downloaded, one restored
        Assert.Equal(p1, local[0].Entry.Id);
    }

    [Fact]
    public void Pools_sort_by_when_they_last_changed_and_filter_by_type()
    {
        Pool(1, "Old_Series", "series", 3); Pool(2, "Fresh_Collection", "collection", 3); Pool(3, "Middle_Series", "series", 3);
        Server("UPDATE Pools SET UpdatedAt = '2024-03-01' WHERE Id = 1; UPDATE Pools SET UpdatedAt = '2026-05-01' WHERE Id = 2; UPDATE Pools SET UpdatedAt = '2025-02-01' WHERE Id = 3;");

        string[] Ids(bool desc, string? category = null) => _watches.GetPoolPage("updated", desc, 1, 50, false, category: category).Items.Select(i => i.Entry.SourceValue).ToArray();
        Assert.Equal(["2", "3", "1"], Ids(desc: true));
        Assert.Equal(["1", "3", "2"], Ids(desc: false));
        Assert.Equal(["3", "1"], Ids(desc: true, "series"));
        Assert.Equal(["2"], Ids(desc: true, "collection"));
        Assert.Equal(1, _watches.GetPoolPage(null, false, 1, 50, false, category: "collection").Total);
    }

    [Fact]
    public void The_online_pool_search_orders_each_way()
    {
        Pool(1, "Bravo", "series", 5); Pool(2, "Alpha", "series", 9); Pool(3, "Charlie", "series", 7);
        Server("UPDATE Pools SET UpdatedAt = '2024-03-01', CreatedAt = '2020-01-01' WHERE Id = 1; UPDATE Pools SET UpdatedAt = '2026-05-01', CreatedAt = '2022-01-01' WHERE Id = 2; UPDATE Pools SET UpdatedAt = '2025-02-01', CreatedAt = '2021-01-01' WHERE Id = 3;");
        var catalog = new CatalogBrowser(_db.Paths.ServerDatabasePath);

        long[] Ids(string order, bool? descending = null) => catalog.SearchPools(null, null, null, null, order, 1, 50, descending).Rows.Select(r => r.Id).ToArray();
        Assert.Equal([2, 3, 1], Ids("updated"));                 // natural: newest first
        Assert.Equal([1, 3, 2], Ids("updated", false));
        Assert.Equal([2, 1, 3], Ids("name"));                    // natural: A-Z (Alpha, Bravo, Charlie)
        Assert.Equal([3, 1, 2], Ids("name", true));              // Z-A
        Assert.Equal([2, 3, 1], Ids("count"));                   // biggest first
        Assert.Equal([1, 3, 2], Ids("count", false));
        Assert.Equal([2, 3, 1], Ids("created"));
        Assert.Equal([1, 3, 2], Ids("created", false));
    }

    [Fact]
    public void Pool_pages_slice_the_list()
    {
        for (var i = 1; i <= 25; i++) Pool(i, $"P{i}", "series", i);
        var page = _watches.GetPoolPage(null, true, 3, 10, true);
        Assert.Equal(["5", "4", "3", "2", "1"], page.Items.Select(i => i.Entry.SourceValue));
        Assert.Equal((25, 3), (page.Total, page.LastPage));
    }

    [Fact]
    public void Pools_added_for_marker_artists_are_cleaned_up_but_real_artists_keep_theirs()
    {
        Pool(1, "A", "series", 1, origin: "auto:unknown_artist");
        Pool(2, "B", "series", 1, origin: "suggested:conditional_dnp");
        Pool(3, "C", "series", 1, origin: "auto:loimu");
        Pool(4, "D", "series", 1, origin: null);

        Assert.Equal(2, _watches.RemovePoolsOfNonArtists());
        Assert.Equal(["4", "3"], _watches.GetPoolPage(null, true, 1, 50, true).Items.Select(i => i.Entry.SourceValue));
        Assert.Equal(0, _watches.RemovePoolsOfNonArtists());
    }

    [Fact]
    public void An_artists_own_pools_are_listed_with_their_stats()
    {
        var pool = Pool(7, "Mine", "series", 4, origin: "auto:alpha"); Pool(8, "Theirs", "series", 4, origin: "auto:beta");
        Local(1, 1); Match(pool, 1);

        var pools = _watches.GetArtistPools("alpha");
        Assert.Equal(["7"], pools.Select(p => p.Entry.SourceValue));
        Assert.Equal(1, pools[0].Stats.Downloaded);
    }

    [Fact]
    public void Characters_split_into_found_enabled_and_custom_and_sort_on_them()
    {
        var a = Artist("alpha"); var b = Artist("bravo");
        App($"""
            INSERT INTO WatchedArtistTags (WatchedItemId, Tag, Kind, IsManual, Enabled) VALUES
                ({a}, 'x_(alpha)', 1, 0, 1), ({a}, 'y_(alpha)', 1, 0, 0), ({a}, 'mine_(alpha)', 1, 1, 1),
                ({b}, 'z_(bravo)', 1, 0, 1), ({a}, 'old', 0, 0, 1);
            """);

        var alpha = _watches.GetArtistPage(null, false, 1, 10).Items.Single(i => i.Entry.SourceValue == "alpha");
        Assert.Equal((2, 2, 1, 1), (alpha.Found, alpha.Enabled, alpha.Custom, alpha.Aliases));
        Assert.Equal("alpha", Names(_watches.GetArtistPage("custom", true, 1, 10))[0]);
        Assert.Equal("alpha", Names(_watches.GetArtistPage("found", true, 1, 10))[0]);
    }

    [Fact]
    public void The_online_artist_list_sorts_by_name_or_post_count_in_either_direction()
    {
        Server("INSERT INTO Tags (Id, Name, Category, PostCount) VALUES (1, 'bravo', 1, 50), (2, 'alpha', 1, 90), (3, 'charlie', 1, 10);");
        var catalog = new CatalogBrowser(_db.Paths.ServerDatabasePath);

        Assert.Equal(["alpha", "bravo", "charlie"], catalog.SearchArtists(null, "posts", true, 1, 10, descending: true).Rows.Select(r => r.Name));
        Assert.Equal(["charlie", "bravo", "alpha"], catalog.SearchArtists(null, "posts", true, 1, 10, descending: false).Rows.Select(r => r.Name));
        Assert.Equal(["alpha", "bravo", "charlie"], catalog.SearchArtists(null, "name", true, 1, 10, descending: false).Rows.Select(r => r.Name));
        Assert.Equal(["charlie", "bravo", "alpha"], catalog.SearchArtists(null, "name", true, 1, 10, descending: true).Rows.Select(r => r.Name));

        var byId = catalog.SearchArtists(null, "id", true, 1, 10, descending: true).Rows;
        Assert.Equal([3L, 2L, 1L], byId.Select(r => r.Id));
        Assert.Equal("charlie", byId[0].Name);
        Assert.Equal(2, catalog.GetArtist("alpha")!.Id);
    }

    [Fact]
    public void The_local_tag_list_can_be_built_again_when_the_counts_change()
    {
        // The counts are a new dictionary after every sync; the second build once met the temporary tables of the first on a pooled
        // connection ("table LocalTagInfo already exists") and the Tags page answered 500 until the pool dropped that connection.
        Server("INSERT INTO Tags (Id, Name, Category, PostCount) VALUES (1, 'fox', 0, 50), (2, 'wolf', 0, 90), (3, 'otter', 0, 10);");
        var catalog = new CatalogBrowser(_db.Paths.ServerDatabasePath);

        var first = catalog.SearchTagsByLocalCount(null, null, descending: true, hideEmpty: false, 1, 10, new Dictionary<string, int> { ["fox"] = 3, ["wolf"] = 1 });
        Assert.Equal(["fox", "wolf"], first.Rows.Select(r => r.Name));

        for (var round = 0; round < 3; round++)
        {
            var next = catalog.SearchTagsByLocalCount(null, null, descending: true, hideEmpty: false, 1, 10, new Dictionary<string, int> { ["otter"] = 5 + round, ["wolf"] = 1 });
            Assert.Equal(["otter", "wolf"], next.Rows.Select(r => r.Name));
        }
    }

    [Fact]
    public void A_disabled_artist_keeps_showing_the_count_of_its_last_match()
    {
        // Disabling clears LastCheckedAt like any edit and a disabled watch is never matched again, so its count used to show as a dash
        // ("pending") although its matches and downloads were all there.
        var kept = Artist("alpha", matchCount: 315);
        var never = _watches.Add(WatchedItemType.Artist, "bravo", "bravo", enabled: false)!.Value;
        var edited = Artist("charlie", matchCount: 40);

        _watches.SetEnabled(kept, false);
        _watches.SetEnabled(edited, true);                         // enabled and changed: waiting for the worker's next match

        var artists = _watches.GetArtistPage("name", false, 1, 10).Items.ToDictionary(i => i.Entry.SourceValue, i => i.Entry);
        Assert.Equal((true, 315, "315"), (artists["alpha"].Matched, artists["alpha"].MatchCount, artists["alpha"].MatchText));
        Assert.False(artists["bravo"].Matched);                    // never matched: still a dash
        Assert.False(artists["charlie"].Matched);                  // enabled again: pending until matched
        Assert.True(_watches.GetAll(WatchedItemType.Artist).Single(e => e.Id == kept).Matched);
        Assert.False(_watches.GetAll(WatchedItemType.Artist).Single(e => e.Id == never).Matched);
    }
}
