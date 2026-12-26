using SpankBank.Core;
using SpankBank.Core.Text;
using SpankBank.Web.Services;

namespace SpankBank.Tests;

[Collection("SiteConfig")]
public class DTextTests
{
    // The parser is a native library built with g++ (src/Native/dtext). Without it these tests have nothing to check.
    private static DTextResult? Parse(string text, string? baseUrl = null) => DText.ToHtml(text, baseUrl: baseUrl);

    [Fact]
    public void Formats_and_escapes()
    {
        if (!DText.IsAvailable) return;
        var html = Parse("[b]bold[/b] and <script>alert(1)</script>")!.Html;
        Assert.Contains("<strong>bold</strong>", html);
        Assert.DoesNotContain("<script>", html);
        Assert.Contains("&lt;script&gt;", html);
    }

    [Fact]
    public void Headings_lists_quotes_and_spoilers()
    {
        if (!DText.IsAvailable) return;
        var html = Parse("h2. Title\n\n* one\n* two\n\n[quote]said[/quote]\n\n[spoiler]hidden[/spoiler]")!.Html;
        Assert.Contains("<h2>Title</h2>", html);
        Assert.Contains("<ul><li>one</li><li>two</li></ul>", html);
        Assert.Contains("<blockquote>", html);
        Assert.Contains("class=\"spoiler\"", html);
    }

    [Fact]
    public void Links_to_posts_pools_wiki_and_searches()
    {
        if (!DText.IsAvailable) return;
        var html = Parse("post #123, pool #45, [[some page]], {{canine rating:s}}")!.Html;
        Assert.Contains("href=\"/posts/123\"", html);
        Assert.Contains("href=\"/pools/45\"", html);
        Assert.Contains("href=\"/wiki_pages/show_or_new?title=some_page\"", html);
        Assert.Contains("href=\"/posts?tags=canine%20rating%3As\"", html);
    }

    [Fact]
    public void Base_url_goes_in_front_of_site_links()
    {
        if (!DText.IsAvailable) return;
        Assert.Contains("href=\"https://e621.net/posts/1\"", Parse("post #1", "https://e621.net")!.Html);
    }

    [Fact]
    public void Thumbs_report_their_posts()
    {
        if (!DText.IsAvailable) return;
        var result = Parse("thumb #7 thumb #9")!;
        Assert.Equal([7L, 9L], result.ThumbPostIds);
        Assert.Contains("thumb-placeholder-link", result.Html);
    }

    [Fact]
    public void Colour_is_dropped_unless_allowed()
    {
        if (!DText.IsAvailable) return;
        Assert.DoesNotContain("style=", Parse("[color=red]red[/color]")!.Html);
    }

    [Fact]
    public void Nothing_in_gives_nothing_out()
    {
        Assert.Null(DText.ToHtml(null));
        if (DText.IsAvailable) Assert.Null(DText.ToHtml("bad\0text"));
    }

    [Fact]
    public void Legacy_tables_become_real_tables()
    {
        const string text = "[ltable]Name|Value\nA|1\nB|2[/ltable]";
        Assert.Equal("[table][thead][tr][th]Name[/th][th]Value[/th][/tr][/thead][tbody][tr][td]A[/td][td]1[/td][/tr][tr][td]B[/td][td]2[/td][/tr][/tbody][/table]",
            DText.PrepareTables(text));
        Assert.Equal("nothing to do", DText.PrepareTables("nothing to do"));
        if (DText.IsAvailable) Assert.Contains("<table", Parse(text)!.Html);
    }

    [Fact]
    public void Escaped_bars_stay_in_their_cell_and_trailing_bars_add_none()
    {
        Assert.Equal("[table][thead][tr][th]a\\|b[/th][th]c[/th][/tr][/thead][tbody][/tbody][/table]", DText.PrepareTables("[ltable]a\\|b|c|[/ltable]"));
    }

    [Theory]
    [InlineData("/posts/123", "/posts/123")]                                  // on this device
    [InlineData("/posts/999", "https://e621.net/posts/999")]                  // not here: the site
    [InlineData("/posts/123#comment-5", "/posts/123")]
    [InlineData("/pools/45", "/pool/45")]
    [InlineData("/posts?tags=canine", "/posts?tags=canine")]
    [InlineData("/wiki_pages/show_or_new?title=x", "https://e621.net/wiki_pages/show_or_new?title=x")]
    [InlineData("/users/3", "https://e621.net/users/3")]
    [InlineData("https://example.com/a", "https://example.com/a")]
    [InlineData("mailto:me@example.com", "mailto:me@example.com")]
    public void Links_are_pointed_at_this_app(string href, string expected)
    {
        SiteConfig.Configure(name => name == "SITE_HOST" ? "e621.net" : null);
        Assert.Equal(expected, DTextLinks.Rewrite(href, new HashSet<long> { 123 }));
    }
}
