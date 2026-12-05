using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace SpankBank.Core.Text;

/// <summary>The HTML of a DText text and the post ids its <c>thumb #id</c> tags asked for.</summary>
public sealed record DTextResult(string Html, IReadOnlyList<long> ThumbPostIds);

/// <summary>
/// e621ng's DText (the markup of descriptions, comments and wiki pages): [b], [quote], [[wiki]], post #123 ...
/// The parser is e621ng's own (src/Native/dtext, a small shared library); the text is HTML-escaped by the parser.
/// <see cref="IsAvailable"/> is false when the library was not built (no g++): callers then show the plain text.
/// </summary>
public static partial class DText
{
    private const string Library = "dtext";

    [DllImport(Library, EntryPoint = "dtext_parse", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr Parse(byte[] input, int length, int inlineMode, int allowColor, int maxThumbs, byte[] baseUrl,
        out IntPtr postIds, out int postCount);

    [DllImport(Library, EntryPoint = "dtext_free", CallingConvention = CallingConvention.Cdecl)]
    private static extern void Free(IntPtr pointer);

    private static readonly Lazy<bool> Available = new(Probe);

    public static bool IsAvailable => Available.Value;

    private static bool Probe()
    {
        try
        {
            return NativeLibrary.TryLoad(Library, typeof(DText).Assembly, DllImportSearchPath.AssemblyDirectory, out var handle)
                   && handle != IntPtr.Zero;
        }
        catch { return false; }
    }

    /// <summary>
    /// Turns DText into HTML. Null when the library is missing or the text cannot be parsed (the caller shows it as it is).
    /// <paramref name="baseUrl"/> is put in front of every address the parser writes ("/posts/1"); leave it empty for relative ones.
    /// </summary>
    public static DTextResult? ToHtml(string? text, bool inline = false, bool allowColor = false, int maxThumbs = 25, string? baseUrl = null)
    {
        if (text is null) return null;
        if (!IsAvailable) return null;
        if (text.Contains('\0')) return null;

        var bytes = Encoding.UTF8.GetBytes(PrepareTables(text));
        var baseBytes = Encoding.UTF8.GetBytes((baseUrl ?? "") + "\0");
        IntPtr result, ids;
        int count;
        try
        {
            result = Parse(bytes, bytes.Length, inline ? 1 : 0, allowColor ? 1 : 0, maxThumbs, baseBytes, out ids, out count);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { return null; }

        if (result == IntPtr.Zero) return null;
        try
        {
            var html = Marshal.PtrToStringUTF8(result) ?? "";
            var posts = new List<long>(count);
            for (var i = 0; i < count; i++) posts.Add(Marshal.ReadInt64(ids, i * sizeof(long)));
            return new DTextResult(html, posts);
        }
        finally
        {
            Free(result);
            if (ids != IntPtr.Zero) Free(ids);
        }
    }

    /// <summary>Port of e621ng's Ruby wrapper (DText.preprocess_for_tables): [ltable] rows split on "|" become a real table.</summary>
    internal static string PrepareTables(string text)
    {
        if (!text.Contains("[ltable]", StringComparison.OrdinalIgnoreCase)) return text;
        return LegacyTable().Replace(text, match =>
        {
            var contents = match.Groups[1].Value.Trim();
            var rowNumber = 0;
            var rows = new StringBuilder();
            foreach (var row in contents.Split('\n'))
            {
                var columns = UnescapedBar().Split(row).ToList();
                while (columns.Count > 0 && columns[^1].Length == 0) columns.RemoveAt(columns.Count - 1); // Ruby's split drops trailing empties
                var cells = string.Concat(columns.Select(column => rowNumber == 0 ? $"[th]{column}[/th]" : $"[td]{column}[/td]"));
                rows.Append(rowNumber == 0 ? $"[thead][tr]{cells}[/tr][/thead][tbody]" : $"[tr]{cells}[/tr]");
                rowNumber++;
            }
            return $"[table]{rows}[/tbody][/table]";
        });
    }

    [GeneratedRegex(@"\[ltable\](.*?)(?:\[/ltable\]|\z)", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex LegacyTable();

    [GeneratedRegex(@"(?<!\\)\|")]
    private static partial Regex UnescapedBar();
}
