using System.Text.RegularExpressions;
using SpankBank.Core;

namespace SpankBank.Web.Services;

/// <summary>Where a link written by the DText parser (an e621 address) points in this app.</summary>
public static partial class DTextLinks
{
    /// <summary>One address from the parser (root-relative, or absolute for outside links) as this app wants it.</summary>
    public static string Rewrite(string href, ISet<long> localPosts)
    {
        if (!href.StartsWith('/')) return href; // outside links, mailto: and so on are left alone

        var post = PostPath().Match(href);
        if (post.Success)
        {
            var id = long.Parse(post.Groups[1].Value);
            return localPosts.Contains(id) ? $"/posts/{id}" : SiteConfig.Url(href);
        }
        var pool = PoolPath().Match(href);
        if (pool.Success) return $"/pool/{pool.Groups[1].Value}";
        if (href.StartsWith("/posts?", StringComparison.Ordinal) || href == "/posts") return href; // a search of what is on this device

        return SiteConfig.Url(href);
    }

    [GeneratedRegex("^/posts/(\\d+)(?:[?#].*)?$")]
    private static partial Regex PostPath();

    [GeneratedRegex("^/pools/(\\d+)(?:[?#].*)?$")]
    private static partial Regex PoolPath();
}
