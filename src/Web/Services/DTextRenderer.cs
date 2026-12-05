using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Razor.TagHelpers;
using SpankBank.Core;
using SpankBank.Core.Text;
using SpankBank.Data.Repositories;

namespace SpankBank.Web.Services;

/// <summary>
/// DText (descriptions) as HTML for this site. The parser (e621ng's own) writes e621 addresses; here they are pointed at this app:
/// posts that are on this device, pools and post searches open locally, everything else (wiki, users, forum, posts this device
/// does not have) opens on the site. <c>thumb #id</c> of a local post becomes its small preview. The parser escapes the text.
/// </summary>
public sealed partial class DTextRenderer
{
    private readonly DownloadedPostsRepository _local;
    private readonly DownloadedPostSearch _search;

    public DTextRenderer(DownloadedPostsRepository local, DownloadedPostSearch search)
    {
        _local = local;
        _search = search;
    }

    /// <summary>The HTML, or null when the library is missing or the text cannot be parsed (show it as plain text).</summary>
    public string? Render(string? text, bool inline = false)
    {
        var parsed = DText.ToHtml(text, inline: inline);
        if (parsed is null) return null;
        var html = parsed.Html;

        // Posts the text links to (post #123, thumb #123): which of them are here.
        var linked = PostHref().Matches(html).Select(m => long.Parse(m.Groups[1].Value)).ToList();
        var local = linked.Count == 0 ? [] : _local.FilterLocal(linked);

        var thumbs = local.Count == 0 ? new Dictionary<long, string>() : LocalThumbs(parsed.ThumbPostIds.Where(local.Contains));
        html = ThumbAnchor().Replace(html, m =>
        {
            var id = long.Parse(m.Groups["id"].Value);
            return thumbs.TryGetValue(id, out var src)
                ? $"""<a class="dtext-link dtext-thumb" href="/posts/{id}" title="post #{id}"><img src="{WebUtility.HtmlEncode(src)}" alt="post #{id}" loading="lazy"></a>"""
                : m.Value;
        });

        return Href().Replace(html, m => $"href=\"{DTextLinks.Rewrite(m.Groups[1].Value, local)}\"");
    }

    private Dictionary<long, string> LocalThumbs(IEnumerable<long> ids)
    {
        var result = new Dictionary<long, string>();
        foreach (var post in _search.GetPosts(ids.ToList()))
            if (Pages.Posts.IndexModel.PreviewUrl(post) is { Length: > 0 } url) result[post.Id] = url;
        return result;
    }

    [GeneratedRegex("href=\"([^\"]*)\"")]
    private static partial Regex Href();

    [GeneratedRegex("href=\"/posts/(\\d+)")]
    private static partial Regex PostHref();

    [GeneratedRegex("<a [^>]*thumb-placeholder-link[^>]*data-id=\"(?<id>\\d+)\"[^>]*>.*?</a>", RegexOptions.Singleline)]
    private static partial Regex ThumbAnchor();
}

/// <summary>&lt;dtext text="@value" /&gt;: a description written in DText. Plain text (as it is) when the parser is not available.</summary>
[HtmlTargetElement("dtext", TagStructure = TagStructure.WithoutEndTag)]
public sealed class DTextTagHelper : TagHelper
{
    private readonly DTextRenderer _renderer;

    public DTextTagHelper(DTextRenderer renderer) => _renderer = renderer;

    public string? Text { get; set; }

    /// <summary>Without the .styled-dtext wrapper (the surrounding element has it already).</summary>
    public bool Bare { get; set; }

    public override void Process(TagHelperContext context, TagHelperOutput output)
    {
        output.TagName = "div";
        output.TagMode = TagMode.StartTagAndEndTag;
        var html = _renderer.Render(Text);
        if (!Bare) output.Attributes.SetAttribute("class", output.Attributes.TryGetAttribute("class", out var existing) ? $"{existing.Value} styled-dtext" : "styled-dtext");
        if (html is null)
        {
            output.Attributes.SetAttribute("style", "white-space: pre-wrap;");
            output.Content.SetContent(Text ?? "");
            return;
        }
        output.Content.SetHtmlContent(html);
    }
}
