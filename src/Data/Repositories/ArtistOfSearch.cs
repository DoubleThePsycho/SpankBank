using SpankBank.Core.Models;

namespace SpankBank.Data.Repositories;

/// <summary>
/// The artist a posts search is about, for the excerpt above the posts: the one artist among its plain tags. A search can have more
/// terms (<c>artist solo rating:s</c>); excluded and optional tags, metatags and wildcards are never counted, and two different artists
/// mean there is no single one.
/// </summary>
public static class ArtistOfSearch
{
    private const int MaxLookups = 12; // a search is a few tags; a long pasted one is not worth a lookup per tag

    /// <param name="lookup">The artist a tag name stands for (an alias gives the real artist), or null when it is no artist tag.</param>
    public static ArtistRow? Find(string? tags, Func<string, ArtistRow?> lookup)
    {
        ArtistRow? found = null;
        var tried = 0;
        foreach (var token in (tags ?? "").ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Distinct())
        {
            if (token is "(" or ")" || token[0] is '-' or '~' || token.IndexOfAny([':', '*']) >= 0) continue; // a group's brackets stand alone; a tag may hold some
            if (++tried > MaxLookups) break;
            var artist = lookup(token);
            if (artist is null || NonArtistTags.Contains(artist.Name)) continue;
            if (found is not null && found.Name != artist.Name) return null;
            found = artist;
        }
        return found;
    }
}
