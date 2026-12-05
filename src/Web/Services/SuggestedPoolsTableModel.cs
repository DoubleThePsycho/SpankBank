using SpankBank.Data.Repositories;

namespace SpankBank.Web.Services;

/// <summary>
/// What the suggested pools table (_SuggestedPoolsTable) needs. <paramref name="ArtistName"/> is set on an artist's own page (no
/// Artist column there; the forms post it as <c>name</c>); without it each row names its artist (<c>artist</c>). With
/// <paramref name="LocalLinks"/> the pool name links to the local pool page instead of the site.
/// </summary>
public sealed record SuggestedPoolsTableModel(IReadOnlyList<PoolSuggestion> Items, string? ArtistName = null, bool LocalLinks = false)
{
    public bool ShowArtist => ArtistName is null;
}
