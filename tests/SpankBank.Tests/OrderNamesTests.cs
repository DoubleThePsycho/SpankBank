using SpankBank.Data.Repositories;

namespace SpankBank.Tests;

public class OrderNamesTests : IDisposable
{
    private readonly TempDatabases _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public void Every_order_the_autocomplete_offers_is_accepted_by_the_search()
    {
        // The page's order-metatags come from DownloadedPostSearch.OrderNames; one of them once came back as "Unsupported order: ...".
        var search = new DownloadedPostSearch(_db.Paths);
        Assert.NotEmpty(DownloadedPostSearch.OrderNames);
        foreach (var name in DownloadedPostSearch.OrderNames)
            Assert.True(search.Search("order:" + name, 1, 10).Error is null, $"order:{name} is offered but not supported");
    }

    [Fact]
    public void The_offered_orders_are_the_names_the_search_knows_each_way_round_once()
    {
        var names = DownloadedPostSearch.OrderNames;
        Assert.Equal(names.Count, names.Distinct().Count());
        Assert.Contains("score", names);
        Assert.Contains("score_asc", names);
        Assert.Contains("random", names);
        Assert.Contains("downloaded", names);
        Assert.Contains("landscape", names);
        Assert.DoesNotContain("landscape_asc", names);   // no direction of its own
        Assert.DoesNotContain("saved", names);           // another name for downloaded
        Assert.Contains("duration", names);
        Assert.DoesNotContain("hot", names);
    }

    [Fact]
    public void An_order_the_search_does_not_know_is_still_refused_by_name()
    {
        Assert.Equal("Unsupported order: created", new DownloadedPostSearch(_db.Paths).Search("order:created", 1, 10).Error);
    }

    [Fact]
    public void Every_term_and_value_the_autocomplete_offers_is_accepted_by_the_search()
    {
        // Terms without a list of values are free text or numbers; these are the samples to try them with.
        var free = new Dictionary<string, string>
        {
            ["limit"] = "5", ["md5"] = "0123456789abcdef0123456789abcdef", ["id"] = ">5", ["score"] = ">5", ["favcount"] = "5..9", ["tagcount"] = "<20",
            ["comment_count"] = "0", ["width"] = ">=100", ["height"] = "<=100", ["filesize"] = ">1000", ["date"] = "2026-01-01",
        };
        var search = new DownloadedPostSearch(_db.Paths);

        foreach (var name in DownloadedPostSearch.Metatags)
        {
            var values = DownloadedPostSearch.MetatagValues.TryGetValue(name, out var offered) ? offered : [];
            if (values.Count == 0) values = [free.GetValueOrDefault(name) ?? throw new Xunit.Sdk.XunitException($"{name}: no values offered and no sample")];
            foreach (var value in values)
                Assert.True(search.Search($"{name}:{value}", 1, 10).Error is null, $"{name}:{value} is offered but not supported");
        }
        foreach (var name in DownloadedPostSearch.MetatagValues.Keys)
            Assert.Contains(name, DownloadedPostSearch.Metatags);
    }

    [Fact]
    public void Posts_without_a_duration_come_last_whichever_way_round()
    {
        // 1 picture (no duration), 2 a short video, 3 a long one.
        foreach (var (id, duration) in new (int, string)[] { (1, "NULL"), (2, "5.5"), (3, "120") })
        {
            var md5 = new string((char)('a' + id), 32);
            _db.Execute(_db.Paths.DeviceDatabasePath,
                $"INSERT INTO Posts (Id, CreatedAt, UpdatedAt, Md5, Rating, Score, FileExt, TagString, SavedAt, Status, IsDeleted, Duration) VALUES ({id}, '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z', '{md5}', 0, 1, 'webm', 'solo', '2026-01-02T00:00:00Z', 0, 0, {duration});");
        }
        var search = new DownloadedPostSearch(_db.Paths);

        Assert.Equal([3L, 2L, 1L], search.Search("order:duration", 1, 10).Items.Select(i => i.Id).ToArray());
        Assert.Equal([2L, 3L, 1L], search.Search("order:duration_asc", 1, 10).Items.Select(i => i.Id).ToArray());
    }
}
