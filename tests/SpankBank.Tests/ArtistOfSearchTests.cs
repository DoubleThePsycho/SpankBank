using SpankBank.Data.Repositories;

namespace SpankBank.Tests;

public class ArtistOfSearchTests
{
    private static readonly Dictionary<string, ArtistRow> Artists = new()
    {
        ["piporete"] = new("piporete", 900, ["pip"], 1),
        ["pip"] = new("piporete", 900, ["pip"], 1),                 // an alias gives the real artist
        ["other_artist"] = new("other_artist", 50, [], 2),
        ["tahlia_(director)"] = new("tahlia_(director)", 70, [], 4),  // brackets are part of many artist tags
        ["unknown_artist"] = new("unknown_artist", 400000, [], 3),  // a marker tag, no person
    };

    private static ArtistRow? Find(string? tags) => ArtistOfSearch.Find(tags, name => Artists.GetValueOrDefault(name));

    [Theory]
    [InlineData("piporete")]
    [InlineData("piporete solo")]
    [InlineData("solo piporete rating:s")]
    [InlineData("  PIPORETE   canine  ")]
    [InlineData("pip piporete")]                // the name and its alias are one artist
    [InlineData("piporete -other_artist")]      // an excluded artist does not count
    [InlineData("piporete ~other_artist")]
    [InlineData("piporete unknown_artist")]     // a marker tag is no artist
    [InlineData("piporete order:score limit:5")]
    [InlineData("piporete ( ~solo ~duo )")]     // a group of optional tags
    public void A_search_with_one_artist_among_its_plain_tags_is_about_that_artist(string tags) => Assert.Equal("piporete", Find(tags)?.Name);

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("solo canine")]                 // no artist tag
    [InlineData("-piporete")]
    [InlineData("~piporete")]
    [InlineData("piporete* ")]
    [InlineData("artist:piporete")]
    [InlineData("unknown_artist")]
    [InlineData("piporete other_artist")]       // two artists: not about one
    [InlineData("( ~piporete ~other_artist )")]
    public void Any_other_search_is_about_no_artist(string? tags) => Assert.Null(Find(tags));

    [Fact]
    public void An_artist_tag_with_brackets_is_found()
    {
        Assert.Equal("tahlia_(director)", Find("tahlia_(director)")?.Name);
        Assert.Equal("tahlia_(director)", Find("solo tahlia_(director) ( ~a ~b )")?.Name);
    }

    [Fact]
    public void A_long_search_is_only_looked_up_for_its_first_tags()
    {
        var lookups = 0;
        var tags = string.Join(' ', Enumerable.Range(0, 50).Select(i => "tag" + i));
        Assert.Null(ArtistOfSearch.Find(tags, _ => { lookups++; return null; }));
        Assert.Equal(12, lookups);
    }
}
