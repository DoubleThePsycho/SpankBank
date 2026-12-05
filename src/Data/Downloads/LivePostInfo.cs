using System.Text.Json;

namespace SpankBank.Data.Downloads;

/// <summary>What the site's own API says a post is right now (the export can be a day old): deleted or not, and its current file.</summary>
public sealed record LivePostInfo(bool Deleted, string? Md5, string? Ext, int? Width, int? Height, long? FileSize)
{
    /// <summary>
    /// Reads the answer of <c>/posts/&lt;id&gt;.json</c>. e621 writes the file as <c>files.meta</c> / <c>files.original</c>, older e621ng
    /// sites as <c>file</c>; both are understood. Null when the text is not a post.
    /// </summary>
    public static LivePostInfo? Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var post = root.TryGetProperty("post", out var inner) && inner.ValueKind == JsonValueKind.Object ? inner : root;
            if (!post.TryGetProperty("flags", out var flags) || flags.ValueKind != JsonValueKind.Object) return null;
            var deleted = flags.TryGetProperty("deleted", out var d) && d.ValueKind == JsonValueKind.True;

            string? md5 = null, ext = null;
            int? width = null, height = null;
            long? size = null;
            if (post.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Object)
            {
                if (files.TryGetProperty("meta", out var meta) && meta.ValueKind == JsonValueKind.Object)
                {
                    md5 = Text(meta, "md5"); ext = Text(meta, "ext"); size = Long(meta, "size");
                }
                if (files.TryGetProperty("original", out var original) && original.ValueKind == JsonValueKind.Object)
                {
                    width = (int?)Long(original, "width"); height = (int?)Long(original, "height");
                }
            }
            else if (post.TryGetProperty("file", out var file) && file.ValueKind == JsonValueKind.Object)
            {
                md5 = Text(file, "md5"); ext = Text(file, "ext"); size = Long(file, "size");
                width = (int?)Long(file, "width"); height = (int?)Long(file, "height");
            }
            if (md5 is { Length: not 32 }) md5 = null;
            return new LivePostInfo(deleted, md5, ext, width, height, size);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long? Long(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;
}
