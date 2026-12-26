using System.Text;
using Microsoft.Data.Sqlite;
using SpankBank.Core.Models;
using SpankBank.Core.Search;

namespace SpankBank.Data.Repositories;

public sealed record SearchPage(IReadOnlyList<PostListItem> Items, long Total, int PageSize, string? Error);

/// <summary>
/// e621-style search over the posts on this device. Tags are matched against the local copy kept in device.sqlite (the worker's
/// <c>LocalCatalogSync</c> keeps it in step with the catalog after every import), so a search never has to look every post up in the
/// catalog; the catalog row is only joined for the columns that are not copied (the comment count) and to show fresh values on the page.
/// </summary>
public sealed class DownloadedPostSearch
{
    private const int MaxPageSize = 320;

    // Tags of the post, space-padded so " tag " matches whole tags only.
    private const string TagsExpr = "(' ' || COALESCE(d.TagString, '') || ' ')";
    private const string TagCountExpr = "(length(TRIM(COALESCE(d.TagString, ''))) - length(replace(TRIM(COALESCE(d.TagString, '')), ' ', '')) + 1)";

    private static readonly Dictionary<string, string> NumericColumns = new()
    {
        ["score"] = "d.Score",
        ["id"] = "d.Id",
        ["width"] = "d.ImageWidth",
        ["height"] = "d.ImageHeight",
        ["filesize"] = "d.FileSize",
        ["favcount"] = "d.FavCount",
        ["comment_count"] = "COALESCE(s.CommentCount, 0)",
        ["tagcount"] = TagCountExpr,
    };

    private static readonly Dictionary<string, string> OrderColumns = new()
    {
        ["id"] = "d.Id",
        ["score"] = "d.Score",
        ["favcount"] = "d.FavCount",
        ["filesize"] = "d.FileSize",
        ["mpixels"] = "(d.ImageWidth * d.ImageHeight)",
        ["tagcount"] = TagCountExpr,
        ["comment_count"] = "COALESCE(s.CommentCount, 0)",
        ["change"] = "d.UpdatedAt",
        ["duration"] = "d.Duration",
        ["favorited"] = "(SELECT f.CreatedAt FROM app.Favorites f WHERE f.PostId = d.Id)",
        ["downloaded"] = "d.SavedAt",
        ["saved"] = "d.SavedAt",
        ["landscape"] = "(d.ImageWidth * 1.0 / NULLIF(d.ImageHeight, 0))",
        ["portrait"] = "(d.ImageWidth * 1.0 / NULLIF(d.ImageHeight, 0))",
    };

    // Orders where a post may have no value (a picture has no duration): those posts come last either way round.
    private static readonly string[] NullsLastOrders = ["duration"];

    // Orders with no direction of their own: the name is the whole value ("saved" is another name for "downloaded").
    private static readonly string[] FlatOrders = ["landscape", "portrait"];
    private static readonly string[] OrderAliases = ["saved"];

    /// <summary>
    /// Every <c>order:</c> value the search accepts, as the autocomplete offers them (the page's <c>order-metatags</c>): the name is
    /// newest/biggest first, <c>_asc</c> the other way round; landscape and portrait have no direction and random none either.
    /// Built from the same table the search sorts with, so an offered value can never come back as "Unsupported order".
    /// </summary>
    public static IReadOnlyList<string> OrderNames { get; } =
        [.. OrderColumns.Keys.Where(name => !OrderAliases.Contains(name))
            .SelectMany(name => FlatOrders.Contains(name) ? [name] : new[] { name, name + "_asc" }),
         "random"];

    /// <summary>
    /// The search terms (<c>name:value</c>) the posts search understands and the autocomplete offers, in the page's <c>metatags</c>.
    /// Terms that are not here still work when typed, but are not offered (<c>fav:</c>, <c>folder:</c>, <c>blacklisted:</c>, <c>md5:</c> aside).
    /// </summary>
    public static IReadOnlyList<string> Metatags { get; } =
    [
        "order", "limit", "rating", "status", "filetype", "type", "md5", "id", "score", "favcount", "tagcount", "comment_count",
        "width", "height", "filesize", "date", "parent", "pool", "inpool", "ischild", "isparent", "stray", "expunged",
    ];

    /// <summary>The values to offer after a term's colon (<c>metatag-values</c>); a term without an entry is free text or a number.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> MetatagValues { get; } = new Dictionary<string, IReadOnlyList<string>>
    {
        ["order"] = OrderNames,
        ["status"] = ["any", "deleted", "active", "custom"],
        ["rating"] = ["safe", "questionable", "explicit"],
        ["filetype"] = ["jpg", "png", "gif", "swf", "webm", "mp4", "webp"],
        ["type"] = ["jpg", "png", "gif", "swf", "webm", "mp4", "webp"],
        ["parent"] = ["any", "none"],
        ["pool"] = ["any", "none"],
        ["inpool"] = ["true", "false"],
        ["ischild"] = ["true", "false"],
        ["isparent"] = ["true", "false"],
        ["stray"] = ["true", "false"],
        ["expunged"] = ["true", "false"],
    };

    // What keeps a local post: an enabled watch that matches it, a favorite star, or being a custom post (negative id: the user added
    // it themselves and no watch could ever match it).
    internal const string StrayKeepers =
        "(d.Id < 0 OR EXISTS (SELECT 1 FROM app.WatchMatches sm JOIN app.WatchedItems sw ON sw.Id = sm.WatchedItemId AND sw.Enabled = 1 WHERE sm.PostId = d.Id)"
        + " OR EXISTS (SELECT 1 FROM app.Favorites sf WHERE sf.PostId = d.Id))";

    private readonly DatabasePaths _paths;

    public DownloadedPostSearch(DatabasePaths paths) => _paths = paths;

    /// <summary>A parsed search: the WHERE for the posts that match, its parameters and the ORDER BY.</summary>
    private sealed record Prepared(string Where, List<(string Name, object Value)> Parameters, string OrderBy, int PageSize, string? Error);

    private static Prepared Prepare(string? text, int defaultPageSize)
    {
        var query = PostSearchQuery.Parse(text);
        var pageSize = Math.Clamp(query.Limit ?? defaultPageSize, 1, MaxPageSize);
        if (query.Error is not null)
            return new Prepared("", [], "", pageSize, query.Error);

        var parameters = new List<(string Name, object Value)>();
        var where = new StringBuilder("d.SavedAt IS NOT NULL AND NOT EXISTS (SELECT 1 FROM app.DeletedPosts dp WHERE dp.PostId = d.Id)");
        // Blacklisted posts stay hidden unless the search says blacklisted:true or blacklisted:any.
        if (!query.Terms.Any(t => t.Name == "blacklisted"))
            where.Append(" AND NOT EXISTS (SELECT 1 FROM app.BlockedPosts bl WHERE bl.PostId = d.Id)");
        string? error = null;

        string P(object value)
        {
            var name = $"$p{parameters.Count}";
            parameters.Add((name, value));
            return name;
        }

        foreach (var tag in query.Required) where.Append(" AND ").Append(TagCondition(tag, P));
        foreach (var tag in query.Excluded) where.Append(" AND NOT ").Append(TagCondition(tag, P));
        foreach (var group in query.AnyOfGroups)
            where.Append(" AND (").Append(string.Join(" OR ", group.Select(tag => TagCondition(tag, P)))).Append(')');

        foreach (var term in query.Terms)
        {
            var condition = MetaCondition(term, P);
            if (condition is null) { error = $"Unsupported search term: {term.Name}:{term.Value}"; break; }
            where.Append(" AND ").Append(term.Negated ? $"NOT ({condition})" : $"({condition})");
        }

        if (error is null && query.StatusSpecified && query.Statuses != PostStatuses.Any)
        {
            // Three exclusive kinds: a custom file (the user's own edit), else deleted on the site, else active.
            var kinds = new List<string>();
            if (query.Statuses.HasFlag(PostStatuses.Custom)) kinds.Add("d.Status = 4");
            if (query.Statuses.HasFlag(PostStatuses.Deleted)) kinds.Add("(d.Status <> 4 AND d.IsDeleted = 1)");
            if (query.Statuses.HasFlag(PostStatuses.Active)) kinds.Add("(d.Status <> 4 AND d.IsDeleted = 0)");
            where.Append(" AND (").Append(string.Join(" OR ", kinds)).Append(')');
        }

        var orderBy = OrderClause(query.Order, ref error);
        if (error is not null) return new Prepared("", [], "", pageSize, error);
        return new Prepared(where.ToString(), parameters, orderBy, pageSize, null);
    }

    public SearchPage Search(string? text, int page, int defaultPageSize)
    {
        var prepared = Prepare(text, defaultPageSize);
        var (where, parameters, orderBy, pageSize, _) = prepared;
        if (prepared.Error is not null) return new SearchPage([], 0, pageSize, prepared.Error);

        using var connection = OpenWithCatalog();

        // One scan: the ids of everything that matches go into a temp table (it goes with the connection); the count and the
        // page both come from it, instead of scanning the posts once for each.
        using (var scan = connection.CreateCommand())
        {
            scan.CommandText = $"CREATE TEMP TABLE hits AS SELECT d.Id AS Id FROM Posts d LEFT JOIN srv.Posts s ON s.Id = d.Id WHERE {where};";
            foreach (var (name, value) in parameters) scan.Parameters.AddWithValue(name, value);
            scan.ExecuteNonQuery();
        }

        long total;
        using (var count = connection.CreateCommand())
        {
            count.CommandText = "SELECT COUNT(*) FROM hits;";
            total = Convert.ToInt64(count.ExecuteScalar());
        }

        // The ids of the page, in order; only then are the posts themselves read.
        var pageIds = new List<long>();
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = $"""
                SELECT d.Id
                FROM hits h JOIN Posts d ON d.Id = h.Id LEFT JOIN srv.Posts s ON s.Id = d.Id
                ORDER BY {orderBy}
                LIMIT $limit OFFSET $offset;
                """;
            cmd.Parameters.AddWithValue("$limit", pageSize);
            cmd.Parameters.AddWithValue("$offset", (long)Math.Max(0, page - 1) * pageSize);
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) pageIds.Add(reader.GetInt64(0));
        }

        var byId = LoadPosts(connection, pageIds).ToDictionary(p => p.Id);
        var items = pageIds.Where(byId.ContainsKey).Select(id => byId[id]).ToList();

        return new SearchPage(items, total, pageSize, null);
    }

    /// <summary>The posts before and after the given one in a search's listing order (null at an end, or when the post is not in the
    /// search or the order is random). Like e621's prev/next arrows on the post page.</summary>
    public (long? Previous, long? Next) Neighbours(string? text, long postId)
    {
        var prepared = Prepare(text, 1);
        if (prepared.Error is not null || prepared.OrderBy == "RANDOM()") return (null, null);

        using var connection = OpenWithCatalog();
        using var scan = connection.CreateCommand();
        scan.CommandText = $"CREATE TEMP TABLE hits AS SELECT d.Id AS Id FROM Posts d LEFT JOIN srv.Posts s ON s.Id = d.Id WHERE {prepared.Where};";
        foreach (var (name, value) in prepared.Parameters) scan.Parameters.AddWithValue(name, value);
        scan.ExecuteNonQuery();

        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT Id, Prev, Next FROM (
              SELECT d.Id AS Id, LAG(d.Id) OVER (ORDER BY {prepared.OrderBy}) AS Prev, LEAD(d.Id) OVER (ORDER BY {prepared.OrderBy}) AS Next
              FROM hits h JOIN Posts d ON d.Id = h.Id LEFT JOIN srv.Posts s ON s.Id = d.Id)
            WHERE Id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", postId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return (null, null);
        return (reader.IsDBNull(1) ? null : reader.GetInt64(1), reader.IsDBNull(2) ? null : reader.GetInt64(2));
    }

    /// <summary>The given posts that are on this device, in no particular order.</summary>
    public IReadOnlyList<PostListItem> GetPosts(IReadOnlyCollection<long> ids)
    {
        if (ids.Count == 0) return [];
        using var connection = OpenWithCatalog();
        return LoadPosts(connection, ids);
    }

    private static List<PostListItem> LoadPosts(SqliteConnection connection, IReadOnlyCollection<long> ids)
    {
        var items = new List<PostListItem>();
        if (ids.Count == 0) return items;

        using var cmd = connection.CreateCommand();
        var placeholders = ids.Select((_, i) => $"$i{i}").ToList();
        cmd.CommandText = $"""
            -- A post whose main file is one of its extra files is drawn from that file (type and md5 for the preview).
            SELECT d.Id, d.Rating, d.CreatedAt, d.UpdatedAt, d.Score, COALESCE(f.Ext, d.FileExt), COALESCE(f.Md5, d.Md5), COALESCE(s.FavCount, 0),
                       COALESCE(d.Duration, s.Duration), COALESCE(s.TagString, d.TagString), COALESCE(s.IsDeleted, 0), d.ExpungedAt IS NOT NULL
            FROM Posts d LEFT JOIN srv.Posts s ON s.Id = d.Id
            LEFT JOIN app.PostMainFile m ON m.PostId = d.Id
            LEFT JOIN app.PostExtraFiles pe ON pe.PostId = m.PostId AND pe.Md5 = m.Md5
            LEFT JOIN app.ExtraFiles f ON f.Md5 = pe.Md5
            WHERE d.SavedAt IS NOT NULL AND d.Id IN ({string.Join(", ", placeholders)});
            """;
        var index = 0;
        foreach (var id in ids) cmd.Parameters.AddWithValue(placeholders[index++], id);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            items.Add(new PostListItem(
                Id: reader.GetInt64(0),
                Rating: (PostRating)reader.GetInt32(1),
                CreatedAt: DateTimeOffset.Parse(reader.GetString(2)),
                UpdatedAt: DateTimeOffset.Parse(reader.GetString(3)),
                Score: reader.GetInt32(4),
                FileExt: reader.IsDBNull(5) ? null : reader.GetString(5),
                Md5: reader.IsDBNull(6) ? null : reader.GetString(6),
                FavCount: reader.GetInt32(7),
                Duration: reader.IsDBNull(8) ? null : reader.GetDouble(8),
                TagString: reader.IsDBNull(9) ? null : reader.GetString(9),
                IsDeleted: reader.GetInt32(10) != 0,
                IsExpunged: reader.GetInt32(11) != 0));
        }
        return items;
    }

    /// <summary>
    /// The pools a post is in, each with the neighbouring posts that are on this device (pool order; posts that are
    /// only online are skipped, because they have no page here). The selected pool comes first, then by name; at most five.
    /// </summary>
    public IReadOnlyList<PoolNavItem> GetPoolNavigation(long postId, long? selectedPoolId)
    {
        using var connection = OpenWithCatalog();

        var pools = new List<(long Id, string Name, string Category, int Count, int Position)>();
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = """
                SELECT pl.Id, pl.Name, pl.Category, pl.PostCount, pp.Position
                FROM srv.PoolPosts pp JOIN srv.Pools pl ON pl.Id = pp.PoolId
                WHERE pp.PostId = $post;
                """;
            cmd.Parameters.AddWithValue("$post", postId);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                pools.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3), reader.GetInt32(4)));
        }

        long? Neighbour(long poolId, int position, string comparison, string direction, out int foundPosition)
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = $"""
                SELECT pp.PostId, pp.Position
                FROM srv.PoolPosts pp JOIN Posts d ON d.Id = pp.PostId AND d.SavedAt IS NOT NULL
                WHERE pp.PoolId = $pool AND pp.Position {comparison} $position
                ORDER BY pp.Position {direction} LIMIT 1;
                """;
            cmd.Parameters.AddWithValue("$pool", poolId);
            cmd.Parameters.AddWithValue("$position", position);
            using var reader = cmd.ExecuteReader();
            if (reader.Read()) { foundPosition = reader.GetInt32(1); return reader.GetInt64(0); }
            foundPosition = 0;
            return null;
        }

        return pools
            .OrderBy(p => p.Id == selectedPoolId ? 0 : 1)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Take(5)
            .Select(p =>
            {
                var first = Neighbour(p.Id, p.Position, "<", "ASC", out var firstPage);
                var previous = Neighbour(p.Id, p.Position, "<", "DESC", out var previousPage);
                var next = Neighbour(p.Id, p.Position, ">", "ASC", out var nextPage);
                var last = Neighbour(p.Id, p.Position, ">", "DESC", out var lastPage);
                return new PoolNavItem(p.Id, p.Name.Replace('_', ' '), p.Category, p.Count, p.Position, p.Id == selectedPoolId,
                    first, firstPage, previous, previousPage, next, nextPage, last, lastPage);
            })
            .ToList();
    }

    /// <summary>How many of the given posts carry each tag, for the sidebar tag list.</summary>
    public IReadOnlyDictionary<string, int> TagFrequencies(IReadOnlyCollection<long> postIds)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        if (postIds.Count == 0) return counts;

        using var connection = OpenWithCatalog();
        using var cmd = connection.CreateCommand();
        var placeholders = postIds.Select((_, i) => $"$i{i}").ToList();
        cmd.CommandText = $"""
            SELECT COALESCE(s.TagString, d.TagString, '')
            FROM Posts d LEFT JOIN srv.Posts s ON s.Id = d.Id
            WHERE d.Id IN ({string.Join(", ", placeholders)});
            """;
        var index = 0;
        foreach (var id in postIds) cmd.Parameters.AddWithValue(placeholders[index++], id);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            foreach (var tag in reader.GetString(0).Split(' ', StringSplitOptions.RemoveEmptyEntries))
                counts[tag] = counts.GetValueOrDefault(tag) + 1;
        return counts;
    }

    // ---------------------------------------------------------------- SQL pieces

    private static string TagCondition(string tag, Func<object, string> p)
    {
        if (!tag.Contains('*'))
            return $"instr({TagsExpr}, {p(" " + tag + " ")}) > 0";

        var like = tag.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_").Replace("*", "%");
        return $"{TagsExpr} LIKE {p("% " + like + " %")} ESCAPE '\\'";
    }

    private static string? MetaCondition(MetaTerm term, Func<object, string> p)
    {
        var value = term.Value;
        switch (term.Name)
        {
            case "rating":
            {
                var rating = value switch
                {
                    "s" or "safe" => (int)PostRating.Safe,
                    "q" or "questionable" => (int)PostRating.Questionable,
                    "e" or "explicit" => (int)PostRating.Explicit,
                    _ => -1,
                };
                return rating < 0 ? null : $"d.Rating = {p(rating)}";
            }
            case "filetype" or "type":
                return value.Length == 0 ? null : $"d.FileExt = {p(value == "jpeg" ? "jpg" : value)} COLLATE NOCASE";
            case "md5":
                if (value.Length == 0) return null;
                var md5 = p(value);
                // The post's own file, or one of the extra files attached to it.
                return $"(d.Md5 = {md5} COLLATE NOCASE OR EXISTS (SELECT 1 FROM app.PostExtraFiles x WHERE x.PostId = d.Id AND x.Md5 = {md5} COLLATE NOCASE))";
            case "parent":
            {
                if (value == "none") return "d.ParentId IS NULL";
                if (value == "any") return "d.ParentId IS NOT NULL";
                var filter = Core.Search.NumericSyntaxParser.Parse(value);
                return filter is null ? null : NumericCondition("d.ParentId", filter, p);
            }
            case "ischild" or "hasparent":
                return value switch { "true" => "d.ParentId IS NOT NULL", "false" => "d.ParentId IS NULL", _ => null };
            case "isparent":
                // Has a child among the local posts.
                return value switch
                {
                    "true" => "EXISTS (SELECT 1 FROM Posts c WHERE c.ParentId = d.Id AND c.SavedAt IS NOT NULL)",
                    "false" => "NOT EXISTS (SELECT 1 FROM Posts c WHERE c.ParentId = d.Id AND c.SavedAt IS NOT NULL)",
                    _ => null,
                };
            case "fav":
                // Favorites are the user's own (SpankBank.sqlite, attached as "app"); there is only one user, so any value but a negative one means "mine".
                return value switch
                {
                    "true" or "me" or "any" => "EXISTS (SELECT 1 FROM app.Favorites f WHERE f.PostId = d.Id)",
                    "false" or "none" => "NOT EXISTS (SELECT 1 FROM app.Favorites f WHERE f.PostId = d.Id)",
                    _ => null,
                };
            case "expunged":
                // The site has removed the post altogether (see LocalCatalogSync); not the same as deleted, which keeps its row.
                return value switch
                {
                    "true" => "d.ExpungedAt IS NOT NULL",
                    "false" => "d.ExpungedAt IS NULL",
                    _ => null,
                };
            case "stray":
                // A local post nothing keeps: no enabled watch matches it and it is not a favorite.
                return value switch
                {
                    "true" => $"NOT ({StrayKeepers})",
                    "false" => StrayKeepers,
                    _ => null,
                };
            case "blacklisted":
                return value switch
                {
                    "true" => "EXISTS (SELECT 1 FROM app.BlockedPosts bl WHERE bl.PostId = d.Id)",
                    "false" => "NOT EXISTS (SELECT 1 FROM app.BlockedPosts bl WHERE bl.PostId = d.Id)",
                    "any" => "1 = 1",
                    _ => null,
                };
            case "folder":
                // A favorites folder: "none" is the unfiled favorites, "any" every filed one, a number that folder only.
                if (value == "none") return "NOT EXISTS (SELECT 1 FROM app.FavoriteFolderPosts fp WHERE fp.PostId = d.Id)";
                if (value == "any") return "EXISTS (SELECT 1 FROM app.FavoriteFolderPosts fp WHERE fp.PostId = d.Id)";
                return long.TryParse(value, out var folderId)
                    ? $"EXISTS (SELECT 1 FROM app.FavoriteFolderPosts fp WHERE fp.PostId = d.Id AND fp.FolderId = {p(folderId)})"
                    : null;
            case "inpool":
                return value switch
                {
                    "true" => "EXISTS (SELECT 1 FROM srv.PoolPosts pp WHERE pp.PostId = d.Id)",
                    "false" => "NOT EXISTS (SELECT 1 FROM srv.PoolPosts pp WHERE pp.PostId = d.Id)",
                    _ => null,
                };
            case "pool":
            {
                if (value == "any") return "EXISTS (SELECT 1 FROM srv.PoolPosts pp WHERE pp.PostId = d.Id)";
                if (value == "none") return "NOT EXISTS (SELECT 1 FROM srv.PoolPosts pp WHERE pp.PostId = d.Id)";
                return long.TryParse(value, out var poolId)
                    ? $"EXISTS (SELECT 1 FROM srv.PoolPosts pp WHERE pp.PostId = d.Id AND pp.PoolId = {p(poolId)})"
                    : null;
            }
            case "date":
            {
                var filter = DateSyntaxParser.Parse(value);
                return filter is null ? null : DateCondition("d.CreatedAt", filter, p);
            }
            default:
                if (NumericColumns.TryGetValue(term.Name, out var column))
                {
                    var filter = NumericSyntaxParser.Parse(value);
                    return filter is null ? null : NumericCondition(column, filter, p);
                }
                return null;
        }
    }

    private static string NumericCondition(string column, NumericFilter filter, Func<object, string> p) => filter.Kind switch
    {
        NumericFilterKind.Exact => $"{column} = {p(filter.Value)}",
        NumericFilterKind.GreaterThan => $"{column} > {p(filter.Value)}",
        NumericFilterKind.LessThan => $"{column} < {p(filter.Value)}",
        NumericFilterKind.GreaterOrEqual => $"{column} >= {p(filter.Value)}",
        NumericFilterKind.LessOrEqual => $"{column} <= {p(filter.Value)}",
        NumericFilterKind.Range => $"{column} BETWEEN {p(filter.Value)} AND {p(filter.High)}",
        NumericFilterKind.List => $"{column} IN ({string.Join(", ", (filter.Items ?? []).Select(i => p(i)))})",
        _ => "0",
    };

    private static string DateCondition(string column, DateFilter filter, Func<object, string> p)
    {
        string Iso(DateTimeOffset d) => d.ToUniversalTime().ToString("o");
        return filter.Kind switch
        {
            DateFilterKind.GreaterThan => $"{column} > {p(Iso(filter.Value))}",
            DateFilterKind.LessThan => $"{column} < {p(Iso(filter.Value))}",
            DateFilterKind.GreaterOrEqual => $"{column} >= {p(Iso(filter.Value))}",
            DateFilterKind.LessOrEqual => $"{column} <= {p(Iso(filter.Value))}",
            DateFilterKind.Range => $"{column} BETWEEN {p(Iso(filter.Value))} AND {p(Iso(filter.High))}",
            _ => "0",
        };
    }

    private static string OrderClause(string? order, ref string? error)
    {
        const string tieBreak = ", d.Id DESC";
        // Newest id first, like e621; the user's own posts (negative ids, the last one added has the lowest) go first of all, or
        // they would sit behind every post of the site.
        if (string.IsNullOrEmpty(order)) return "(d.Id < 0) DESC, ABS(d.Id) DESC";
        if (order == "random") return "RANDOM()";

        var ascending = false;
        var name = order;
        if (name.EndsWith("_asc")) { ascending = true; name = name[..^4]; }
        else if (name.EndsWith("_desc")) name = name[..^5];
        if (name == "portrait") ascending = !ascending; // portrait is narrowest first

        if (!OrderColumns.TryGetValue(name, out var column))
        {
            error = $"Unsupported order: {order}";
            return "d.Id";
        }

        var nullsLast = NullsLastOrders.Contains(name) ? $"({column} IS NULL), " : "";
        return $"{nullsLast}{column} {(ascending ? "ASC" : "DESC")}{tieBreak}";
    }

    // The device database with the catalog attached as "srv" and the app state as "app". Not pooled: a pooled connection would keep the attachment.
    private SqliteConnection OpenWithCatalog()
    {
        var connection = new SqliteConnection($"Data Source={_paths.DeviceDatabasePath};Pooling=False");
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"ATTACH DATABASE '{_paths.ServerDatabasePath.Replace("'", "''")}' AS srv; ATTACH DATABASE '{_paths.AppDatabasePath.Replace("'", "''")}' AS app;";
        cmd.ExecuteNonQuery();
        return connection;
    }
}

/// <summary>One pool's navigation bar on a post page. The ids are the nearest posts on this device, or null at the ends.</summary>
public sealed record PoolNavItem(
    long PoolId, string Name, string Category, int PostCount, int Page, bool Selected,
    long? FirstId, int FirstPage, long? PreviousId, int PreviousPage, long? NextId, int NextPage, long? LastId, int LastPage);
