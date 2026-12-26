using Microsoft.Data.Sqlite;
using SpankBank.Core.Models;

namespace SpankBank.Data.Repositories;

/// <summary>A matched post that is not on this device: lost (deleted on the site, no archive has it), pending (still to be fetched) or unwanted (deleted as an inferior version or low-effort edit).</summary>
/// <param name="IsLost">Lost (deleted and no archive has it) rather than pending.</param>
/// <param name="LastError">Why the last attempt failed (the lost reason), if any.</param>
/// <param name="QueuedImport">An uploaded file is waiting for the worker.</param>
/// <param name="ImportError">The worker could not use the uploaded file.</param>
/// <param name="DeletionReason">The site's reason for deleting the post, when known (what makes an unwanted post unwanted).</param>
public sealed record MissingPost(long Id, string Md5, string Ext, bool IsDeleted, bool IsLost, int Rating, int Score, string CreatedAt, long? FileSize,
    int? Width, int? Height, string TagString, string? LastError, bool QueuedImport, string? ImportError, string? DeletionReason = null);

public sealed partial class WatchesRepository
{
    // The same rules as GetPostStats: lost = a recorded "deleted and not found" failure, or a post the export no longer lists (expunged: never
    // fetched automatically, a file can be added by hand); pending = not tried yet or waiting for a retry.
    private const string MissingFrom = $"""
        FROM WatchMatches m
        JOIN srv.Posts p ON p.Id = m.PostId
        LEFT JOIN dev.Posts d ON d.Id = m.PostId AND d.SavedAt IS NOT NULL
        LEFT JOIN DownloadAttempts x ON x.PostId = m.PostId AND {LostCondition}
        LEFT JOIN BlockedPosts b ON b.PostId = m.PostId
        LEFT JOIN DeletedPosts g ON g.PostId = m.PostId
        LEFT JOIN LocalImports i ON i.PostId = m.PostId
        LEFT JOIN DownloadAttempts a ON a.PostId = m.PostId
        LEFT JOIN DeletionReasons r ON r.PostId = m.PostId
        LEFT JOIN srv.PostsNotInExport k ON k.Id = m.PostId
        """;

    private const string MissingWhere = "m.WatchedItemId = $watch AND d.Id IS NULL AND (x.PostId IS NOT NULL OR (b.PostId IS NULL AND g.PostId IS NULL))";

    /// <summary>The lost and pending posts of a watch together (or, with <paramref name="unwanted"/>, only the unwanted ones), newest id first.</summary>
    public WatchPage<MissingPost> GetMissingPosts(long watchId, int page, int pageSize, bool unwanted = false)
    {
        var where = $"{MissingWhere} AND {(unwanted ? "" : "NOT ")}{UnwantedCondition}";
        page = Math.Max(1, page);
        pageSize = Math.Max(1, pageSize);
        using var connection = OpenWithDevice(attachServer: true);

        using var count = connection.CreateCommand();
        count.CommandText = $"SELECT COUNT(*) {MissingFrom} WHERE {where};";
        count.Parameters.AddWithValue("$watch", watchId);
        var total = Convert.ToInt32(count.ExecuteScalar());

        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT p.Id, COALESCE(p.Md5, ''), COALESCE(p.FileExt, ''), p.IsDeleted, x.PostId IS NOT NULL OR k.Id IS NOT NULL, p.Rating, COALESCE(p.Score, 0), p.CreatedAt, p.FileSize,
                   p.ImageWidth, p.ImageHeight, COALESCE(p.TagString, ''),
                   COALESCE(a.LastError, CASE WHEN k.Id IS NOT NULL THEN 'Expunged: no longer on the site, and not fetched automatically.' END), i.PostId IS NOT NULL, i.Error, r.Reason
            {MissingFrom}
            WHERE {where}
            ORDER BY p.Id DESC LIMIT $limit OFFSET $offset;
            """;
        cmd.Parameters.AddWithValue("$watch", watchId);
        cmd.Parameters.AddWithValue("$limit", pageSize);
        cmd.Parameters.AddWithValue("$offset", (page - 1) * pageSize);
        var items = new List<MissingPost>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            items.Add(new MissingPost(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3) != 0, reader.GetInt32(4) != 0, reader.GetInt32(5), reader.GetInt32(6),
                reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetInt64(8), reader.IsDBNull(9) ? null : reader.GetInt32(9), reader.IsDBNull(10) ? null : reader.GetInt32(10),
                reader.GetString(11), reader.IsDBNull(12) ? null : reader.GetString(12), reader.GetInt32(13) != 0, reader.IsDBNull(14) ? null : reader.GetString(14), reader.IsDBNull(15) ? null : reader.GetString(15)));
        return new WatchPage<MissingPost>(items, total, page, pageSize);
    }

    /// <summary>The catalog's tag string of a post (space separated), or null when the post is not in the catalog.</summary>
    public string? GetCatalogTagString(long postId)
    {
        using var connection = OpenWithDevice(attachServer: true);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(TagString, '') FROM srv.Posts WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$id", postId);
        return cmd.ExecuteScalar() as string;
    }
}
