namespace SpankBank.Data.Repositories;

/// <summary>
/// Autocomplete entries for tags that posts on this device carry but the catalog has no row for. The export leaves out
/// tags without live posts (an artist whose posts were all deleted, like a watched artist that is gone from the site),
/// so the tag import removes them, yet the local posts still hold the name in their tag string. They show with an
/// online count of 0, after the catalog's own matches.
/// </summary>
public static class LocalOnlyTags
{
    /// <param name="term">What the user typed ("*" is a wildcard, otherwise a prefix).</param>
    /// <param name="category">The category the box asks for, or null for any.</param>
    /// <param name="localCounts">Every tag some local post carries, with its count.</param>
    /// <param name="isInCatalog">Which of the candidate names have a catalog row (they are left to the normal search).</param>
    /// <param name="watchedArtists">Artist watches; their names are artist tags (category 1), anything else counts as general.</param>
    public static IReadOnlyList<TagSuggestion> Find(
        string term, int? category, int room,
        IReadOnlyDictionary<string, int> localCounts,
        Func<IReadOnlyCollection<string>, ISet<string>> isInCatalog,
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

        var known = isInCatalog(candidates.Select(c => c.Key).ToList());
        var result = new List<TagSuggestion>();
        foreach (var (name, _) in candidates)
        {
            if (known.Contains(name)) continue;
            var tagCategory = watchedArtists.Contains(name) ? 1 : 0;
            if (category is not null && category != tagCategory) continue;
            result.Add(new TagSuggestion(0, name, tagCategory, 0, null));
            if (result.Count == room) break;
        }
        return result;
    }

    /// <summary>
    /// What the sidebars know about a tag the catalog has no row for: an artist tag when a watch has its name (the
    /// export dropped it with its last live post), otherwise a general tag.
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
