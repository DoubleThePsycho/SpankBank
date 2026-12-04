using System.Text.Json;
using System.Text.RegularExpressions;

namespace SpankBank.Data.Downloads;

/// <summary>What a deletion reason means to the "skip inferior versions and low-effort edits" setting.</summary>
public enum DeletionKind
{
    /// <summary>Any other reason (or none known): the post is still worth recovering.</summary>
    Other,
    /// <summary>"Duplicate or inferior version of another post".</summary>
    Inferior,
    /// <summary>"Does not meet minimum quality standards (Trivial or low quality edit)".</summary>
    LowEffortEdit,
}

/// <summary>
/// Reads the site's deletion reasons: the records of <c>/post_deletions.json</c> (e621ng since late November 2026), or, from a site
/// that has not moved deletions out of flags yet, the post flags of type "deletion" from <c>/post_flags.json</c>.
/// </summary>
public static partial class DeletionReasons
{
    public static DeletionKind Classify(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) return DeletionKind.Other;
        if (InferiorVersion().IsMatch(reason)) return DeletionKind.Inferior;
        if (LowEffortEdit().IsMatch(reason)) return DeletionKind.LowEffortEdit;
        return DeletionKind.Other;
    }

    /// <summary>
    /// A reason as plain words: the site's [[tag|text]] and [[tag]] links become their text, and the "takedown #123: " it
    /// starts with for a takedown is dropped (the number means nothing here).
    /// </summary>
    public static string PlainText(string reason)
        => TakedownPrefix().Replace(WikiLink().Replace(reason, m => m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value.Replace('_', ' ')).Trim(), "");

    /// <summary>The value stored in <c>DeletionReasons.Kind</c>: null for <see cref="DeletionKind.Other"/>.</summary>
    public static string? StoredKind(DeletionKind kind) => kind switch
    {
        DeletionKind.Inferior => "inferior",
        DeletionKind.LowEffortEdit => "edit",
        _ => null,
    };

    /// <summary>
    /// The reason of each requested post's latest deletion (null when it has none), from a <c>post_deletions.json</c> answer or a
    /// legacy <c>post_flags.json</c> one. A deletion that was undone (<c>is_undeleted</c>) does not count, and neither does a plain
    /// flag (legacy answers carry a <c>type</c>). Null when the answer is not a list (an error object, an HTML page).
    /// </summary>
    public static IReadOnlyDictionary<long, string?>? Parse(string json, IEnumerable<long> requested)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return null;

            var latest = new Dictionary<long, (long RecordId, string Reason)>();
            foreach (var record in document.RootElement.EnumerateArray())
            {
                if (record.ValueKind != JsonValueKind.Object
                    || !record.TryGetProperty("post_id", out var post) || !post.TryGetInt64(out var postId)
                    || !record.TryGetProperty("id", out var idElement) || !idElement.TryGetInt64(out var recordId)
                    || !record.TryGetProperty("reason", out var reason) || reason.ValueKind != JsonValueKind.String) continue;
                // Legacy flag answers say what each flag is; deletion records have no type.
                if (record.TryGetProperty("type", out var type) && type.GetString() != "deletion") continue;
                if (record.TryGetProperty("is_undeleted", out var undone) && undone.ValueKind == JsonValueKind.True) continue;

                if (!latest.TryGetValue(postId, out var known) || recordId > known.RecordId) latest[postId] = (recordId, reason.GetString()!);
            }

            return requested.Distinct().ToDictionary(id => id, id => latest.TryGetValue(id, out var found) ? found.Reason : null);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"\[\[([^\]|]*)\|([^\]]*)\]\]|\[\[([^\]]*)\]\]")]
    private static partial Regex WikiLink();

    [GeneratedRegex(@"^takedown\s*#\d+:\s*", RegexOptions.IgnoreCase)]
    private static partial Regex TakedownPrefix();

    [GeneratedRegex(@"inferior version", RegexOptions.IgnoreCase)]
    private static partial Regex InferiorVersion();

    [GeneratedRegex(@"trivial (?:or low[- ]quality )?edit|low[- ]effort edit", RegexOptions.IgnoreCase)]
    private static partial Regex LowEffortEdit();
}
