using SpankBank.Core.Models;

namespace SpankBank.Data.Repositories;

public sealed record PostListItem(
    long Id,
    PostRating Rating,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    int Score,
    string? FileExt,
    string? Md5,
    int FavCount,
    double? Duration = null,
    string? TagString = null,
    /// <summary>Deleted on the site (the catalog says so); the file here is what is left of it. Shown as a trash icon on the thumbnail.</summary>
    bool IsDeleted = false,
    /// <summary>The site no longer has the post at all (expunged by staff, see LocalCatalogSync). Shown as a ghost icon on the thumbnail.</summary>
    bool IsExpunged = false
)
{
    private static readonly string[] VideoExtensions = ["webm", "mp4", "swf"];

    public bool IsVideo => FileExt is not null && VideoExtensions.Contains(FileExt, StringComparer.OrdinalIgnoreCase);

    private bool HasTag(string tag) => TagString is not null && (" " + TagString + " ").Contains(" " + tag + " ", StringComparison.Ordinal);

    /// <summary>Not a still image: e621's "animated" tag, or a video file.</summary>
    public bool IsAnimated => IsVideo || HasTag("animated");

    /// <summary>The tags the thumbnail badges key off (same names as e621ng's data-tags): animated, sound, sound_warning.</summary>
    public string BadgeTags
        => string.Join(' ', new[] { IsAnimated ? "animated" : null, HasTag("sound") ? "sound" : null, HasTag("sound_warning") ? "sound_warning" : null }.Where(t => t is not null));

    /// <summary>"0:45" or "1:02:03" for videos with a known length, else null.</summary>
    public string? DurationText
    {
        get
        {
            if (!IsAnimated || Duration is not > 0) return null;
            // Seconds are floored, but a sub-second clip still reads 0:01 (as e621ng's duration_text).
            var t = TimeSpan.FromSeconds(Math.Max(Math.Floor(Duration.Value), 1));
            return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
        }
    }
}
