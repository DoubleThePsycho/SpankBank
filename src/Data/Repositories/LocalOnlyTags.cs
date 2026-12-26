using SpankBank.Core.Models;

namespace SpankBank.Data.Repositories;

/// <summary>
/// Autocomplete entries for tags that posts on this device carry but the catalog's normal search does not offer: the catalog has no row for
/// them, or only the row the tag import keeps for a tag the export stopped listing (no live posts, so the normal search leaves it out).
/// The export drops such a tag with its last live post (an artist whose posts were all removed, like a watched artist that is gone from
/// the site), yet the local posts still hold the name in their tag string. A kept row gives the real category; a tag with no row at all
/// (dropped before rows were kept) is guessed, see <see cref="Unlisted"/>. They show with an online count of 0, after the catalog's own
/// matches. Only tags some local post carries are offered, never an arbitrary kept row.
/// </summary>
public static class LocalOnlyTags
{
    /// <summary>
    /// What the tag box shows for <paramref name="term"/>: the catalog's matches, then (while there is room) the local-only tags.
    /// </summary>
    public static IReadOnlyList<TagSuggestion> Complete(
        TagsRepository tags, string term, int? category, IReadOnlyDictionary<string, int> localCounts, ISet<string> watchedArtists, int limit = 20)
    {
        var found = tags.Autocomplete(term, category, limit).ToList();
        if (found.Count < limit)
            found.AddRange(Find(term, category, limit - found.Count, localCounts, tags.GetTagInfo, watchedArtists));
        return found;
    }

    /// <param name="term">What the user typed ("*" is a wildcard, otherwise a prefix).</param>
    /// <param name="category">The category the box asks for, or null for any.</param>
    /// <param name="localCounts">Every tag some local post carries, with its count.</param>
    /// <param name="lookup">The catalog rows of the candidate names (a name without a row is left out of the answer).</param>
    /// <param name="watchedArtists">Artist watches; for a tag with no catalog row their names are artist tags (category 1), anything else counts as general.</param>
    public static IReadOnlyList<TagSuggestion> Find(
        string term, int? category, int room,
        IReadOnlyDictionary<string, int> localCounts,
        Func<IReadOnlyCollection<string>, IReadOnlyList<TagInfo>> lookup,
        ISet<string> watchedArtists)
    {
        var pattern = term.Trim().ToLowerInvariant().Replace(' ', '_');
        if (pattern.Length == 0 || room <= 0) return [];

        var candidates = localCounts
            .Where(t => Matches(t.Key, pattern))
            .OrderByDescending(t => t.Value)
            .ThenBy(t => t.Key, StringComparer.Ordinal)
            .Take(200)
            .ToList();
        if (candidates.Count == 0) return [];

        var rows = lookup(candidates.Select(c => c.Key).ToList()).ToDictionary(t => t.Name, StringComparer.Ordinal);
        var result = new List<TagSuggestion>();
        foreach (var (name, _) in candidates)
        {
            rows.TryGetValue(name, out var row);
            if (row is { PostCount: > 0 }) continue; // the normal search offers it
            var tagCategory = row?.Category ?? (watchedArtists.Contains(name) ? 1 : 0);
            if (category is not null && category != tagCategory) continue;
            if (tagCategory == 1 && category == 1 && NonArtistTags.Contains(name)) continue; // the artist box never offers marker tags
            result.Add(new TagSuggestion(row?.Id ?? 0, name, tagCategory, 0, null));
            if (result.Count == room) break;
        }
        return result;
    }

    /// <summary>
    /// What the sidebars know about a tag the catalog has no row for at all: an artist tag when a watch has its name, otherwise a
    /// general tag. Only a guess, and only for tags dropped before the tag import started keeping rows; a catalog copy from before
    /// that (its Tags table) would give the real categories.
    /// </summary>
    public static TagInfo Unlisted(string name, ISet<string> watchedArtists) => new(name, watchedArtists.Contains(name) ? 1 : 0, 0);

    private static bool Matches(string name, string pattern)
    {
        if (!pattern.Contains('*')) return name.StartsWith(pattern, StringComparison.Ordinal);
        var parts = pattern.Split('*');
        var position = 0;
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (part.Length == 0) continue;
            var found = name.IndexOf(part, position, StringComparison.Ordinal);
            if (found < 0 || (i == 0 && found != 0)) return false;
            position = found + part.Length;
        }
        return parts[^1].Length == 0 || name.EndsWith(parts[^1], StringComparison.Ordinal);
    }
}
