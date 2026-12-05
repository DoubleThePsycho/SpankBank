using System.Text.RegularExpressions;

namespace SpankBank.Web.Services;

/// <summary>
/// Makes the free text of a refresh result or an import error fit a table: a result becomes one short line per sentence, and a
/// checksum mismatch ("file: checksum mismatch (expected X, got Y).") loses its two long hashes, which go to a dialog instead.
/// </summary>
public static partial class RunResult
{
    public sealed record Mismatch(string Expected, string Got);

    [GeneratedRegex(@"\s*\(expected ([0-9a-fA-F]+), got ([0-9a-fA-F]+)\)")]
    private static partial Regex MismatchPattern();

    /// <summary>The text without the hashes, and the hashes when there were any.</summary>
    public static (string Text, Mismatch? Mismatch) Split(string? text, string? fileName = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return ("", null);
        var match = MismatchPattern().Match(text);
        Mismatch? mismatch = null;
        if (match.Success)
        {
            mismatch = new Mismatch(match.Groups[1].Value, match.Groups[2].Value);
            text = text.Remove(match.Index, match.Length);
        }
        // The File column already names the file.
        if (fileName is not null && text.StartsWith(fileName + ": ", StringComparison.Ordinal)) text = text[(fileName.Length + 2)..];
        text = text.Trim();
        if (text.Length > 0) text = char.ToUpperInvariant(text[0]) + text[1..];
        return (text, mismatch);
    }

    /// <summary>
    /// The refresh result on one short line. The worker now writes it that way; results stored by older versions ("... Updated the
    /// tags of 725 local posts. Matched 389,348 posts for 4314 watches. Added 6 pools.") are shortened to match.
    /// </summary>
    public static string Compact(string text)
    {
        text = OldTagSync().Replace(text, "");
        text = OldMatched().Replace(text, " Matched $1 posts.");
        text = OldPoolsAdded().Replace(text, ", added $1 pools.");
        if (!text.EndsWith('.') && text.StartsWith("Imported")) text += ".";
        return text.Trim();
    }

    [GeneratedRegex(@"\s*Updated the tags of [\d,]+ local posts\.")]
    private static partial Regex OldTagSync();

    [GeneratedRegex(@"\s*Matched ([\d,]+) posts for \d+ watches\.")]
    private static partial Regex OldMatched();

    [GeneratedRegex(@"\.\s*Added (\d+) pools\.")]
    private static partial Regex OldPoolsAdded();
}
