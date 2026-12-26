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
        Assert.DoesNotContain("duration", names);        // was offered once, never supported
        Assert.DoesNotContain("hot", names);
    }

    [Fact]
    public void An_order_the_search_does_not_know_is_still_refused_by_name()
    {
        Assert.Equal("Unsupported order: duration", new DownloadedPostSearch(_db.Paths).Search("order:duration", 1, 10).Error);
    }
}
