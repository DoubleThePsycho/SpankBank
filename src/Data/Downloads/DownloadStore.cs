using Microsoft.Data.Sqlite;
using SpankBank.Core.Models;

namespace SpankBank.Data.Downloads;

/// <summary>The download queue: which matched posts still need a file, and the bookkeeping around fetching them.</summary>
public sealed class DownloadStore
{
    private readonly DatabasePaths _paths;

    public DownloadStore(DatabasePaths paths) => _paths = paths;

    /// <summary>
    /// Matched posts of enabled watches that are neither on this device, blacklisted nor waiting out a retry delay.
    /// Posts the export does not mark deleted come first. The deleted ones have to be looked for at their sources and in the
    /// Wayback Machine, which is slow and rate-limited, so they only get a few places per batch and never hold up the files e621 serves.
    /// Posts the export no longer lists (expunged, for copyright, legal or safety reasons that the catalog cannot tell apart) are never in
    /// the queue: they are not fetched or recovered automatically. The catalog keeps their row and a file can still be added by hand.
    /// </summary>
    /// <param name="includeDeleted">False while the Wayback Machine is off limits: deleted posts can only come from there (or their sources).</param>
    /// <param name="skipInferiorDeleted">
    /// True for the "skip inferior versions and low-effort edits" setting: deleted posts only qualify once their deletion
    /// reason is known (<see cref="PostsNeedingDeletionReason"/>) and is neither of those.
    /// </param>
    public IReadOnlyList<long> NextPending(int limit, DateTimeOffset now, bool includeDeleted = true, bool skipInferiorDeleted = false)
    {
        using var connection = OpenAttached();
        var reserved = limit >= 6 ? limit / 6 : 0;
        var ids = QueryPending(connection, limit - reserved, now, PendingKind.NotDeleted, skipInferiorDeleted);
        // Room the normal posts did not fill goes to the deleted ones too.
        if (includeDeleted) ids.AddRange(QueryPending(connection, limit - ids.Count, now, PendingKind.Deleted, skipInferiorDeleted));
        return ids;
    }

    private enum PendingKind { NotDeleted, Deleted }

    /// <summary>
    /// The posts the downloader may fetch, before the lane: matched by an enabled watch, not on this device, not waiting out a retry, not
    /// blacklisted or binned, and still listed by the export. <see cref="NextPending"/> and <see cref="CountPending"/> both start here, so the
    /// count is the queue's own. Needs <c>m</c> = WatchMatches, <c>p</c> = srv.Posts and <c>$now</c>.
    /// </summary>
    private const string PendingFrom = """
        FROM WatchMatches m
        JOIN WatchedItems w ON w.Id = m.WatchedItemId AND w.Enabled = 1
        LEFT JOIN srv.Posts p ON p.Id = m.PostId
        WHERE NOT EXISTS (SELECT 1 FROM dev.Posts d WHERE d.Id = m.PostId AND d.SavedAt IS NOT NULL)
          AND NOT EXISTS (SELECT 1 FROM DownloadAttempts a WHERE a.PostId = m.PostId AND a.NextAttemptAt > $now)
          AND NOT EXISTS (SELECT 1 FROM BlockedPosts b WHERE b.PostId = m.PostId)
          AND NOT EXISTS (SELECT 1 FROM DeletedPosts x WHERE x.PostId = m.PostId)
          AND NOT EXISTS (SELECT 1 FROM srv.PostsNotInExport k WHERE k.Id = m.PostId)
        """;

    /// <summary>The condition that puts a post in a queue lane: not deleted on the site, or deleted (with a known, wanted reason when that setting is on).</summary>
    private static string Lane(PendingKind kind, bool skipInferiorDeleted) => kind == PendingKind.NotDeleted
        ? "COALESCE(p.IsDeleted, 0) = 0"
        : skipInferiorDeleted
            ? "(p.IsDeleted = 1 AND EXISTS (SELECT 1 FROM DeletionReasons r WHERE r.PostId = m.PostId AND r.Kind IS NULL))"
            : "p.IsDeleted = 1";

    private static List<long> QueryPending(SqliteConnection connection, int limit, DateTimeOffset now, PendingKind kind, bool skipInferiorDeleted)
    {
        if (limit <= 0) return [];

        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT DISTINCT m.PostId {PendingFrom} AND {Lane(kind, skipInferiorDeleted)} LIMIT $limit;";
        cmd.Parameters.AddWithValue("$now", now.ToString("o"));
        cmd.Parameters.AddWithValue("$limit", limit);
        using var reader = cmd.ExecuteReader();
        var ids = new List<long>();
        while (reader.Read()) ids.Add(reader.GetInt64(0));
        return ids;
    }

    /// <summary>
    /// Posts marked lost before sources were tried are looked at again when a source address exists for them (they would
    /// otherwise wait out the 30-day retry).
    /// </summary>
    /// <returns>How many posts will be tried again.</returns>
    public int RetryLostWithSources(DateTimeOffset now)
    {
        using var connection = OpenAttached();
        var retry = new List<long>();
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = """
                SELECT a.PostId, p.Source
                FROM DownloadAttempts a JOIN srv.Posts p ON p.Id = a.PostId
                WHERE a.LastError LIKE 'Deleted on % and not found%' AND a.NextAttemptAt > $now AND p.Source IS NOT NULL;
                """;
            cmd.Parameters.AddWithValue("$now", now.ToString("o"));
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var source = reader.GetString(1);
                if (SourceLinks.DirectFileUrls(source).Count > 0 || SourceLinks.InkbunnySubmissionIds(source).Count > 0) retry.Add(reader.GetInt64(0));
            }
        }

        using var transaction = connection.BeginTransaction();
        foreach (var id in retry)
        {
            using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = "UPDATE DownloadAttempts SET NextAttemptAt = $now WHERE PostId = $id;";
            update.Parameters.AddWithValue("$now", now.ToString("o"));
            update.Parameters.AddWithValue("$id", id);
            update.ExecuteNonQuery();
        }
        transaction.Commit();
        return retry.Count;
    }

    /// <summary>How many posts <see cref="NextPending"/> can hand out in total (both lanes, however many batches that takes).</summary>
    public int CountPending(DateTimeOffset now, bool skipInferiorDeleted = false)
    {
        using var connection = OpenAttached();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(DISTINCT m.PostId) {PendingFrom} AND ({Lane(PendingKind.NotDeleted, skipInferiorDeleted)} OR {Lane(PendingKind.Deleted, skipInferiorDeleted)});";
        cmd.Parameters.AddWithValue("$now", now.ToString("o"));
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    /// <summary>
    /// Pending posts the export marks deleted whose deletion reason has not been looked up yet (posts the export no longer lists have no
    /// reason to look up and are never in the queue; same conditions as
    /// <see cref="NextPending"/>, except that a retry delay does not matter: the lookup is cheap and keeps no attempt).
    /// </summary>
    public IReadOnlyList<long> PostsNeedingDeletionReason(int limit)
    {
        using var connection = OpenAttached();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT DISTINCT m.PostId
            FROM WatchMatches m
            JOIN WatchedItems w ON w.Id = m.WatchedItemId AND w.Enabled = 1
            JOIN srv.Posts p ON p.Id = m.PostId AND p.IsDeleted = 1
            WHERE NOT EXISTS (SELECT 1 FROM srv.PostsNotInExport k WHERE k.Id = m.PostId)
              AND NOT EXISTS (SELECT 1 FROM dev.Posts d WHERE d.Id = m.PostId AND d.SavedAt IS NOT NULL)
              AND NOT EXISTS (SELECT 1 FROM BlockedPosts b WHERE b.PostId = m.PostId)
              AND NOT EXISTS (SELECT 1 FROM DeletedPosts x WHERE x.PostId = m.PostId)
              AND NOT EXISTS (SELECT 1 FROM DeletionReasons r WHERE r.PostId = m.PostId)
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", limit);
        using var reader = cmd.ExecuteReader();
        var ids = new List<long>();
        while (reader.Read()) ids.Add(reader.GetInt64(0));
        return ids;
    }

    /// <summary>
    /// Posts on this device that the catalog says are deleted and whose deletion reason has not been looked up yet, for the
    /// reason shown on the post page (independent of the skip setting).
    /// </summary>
    public IReadOnlyList<long> LocalDeletedPostsNeedingReason(int limit)
    {
        using var connection = OpenAttached();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT d.Id
            FROM dev.Posts d JOIN srv.Posts p ON p.Id = d.Id AND p.IsDeleted = 1
            WHERE d.SavedAt IS NOT NULL
              AND NOT EXISTS (SELECT 1 FROM srv.PostsNotInExport k WHERE k.Id = d.Id)
              AND NOT EXISTS (SELECT 1 FROM DeletionReasons r WHERE r.PostId = d.Id)
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", limit);
        using var reader = cmd.ExecuteReader();
        var ids = new List<long>();
        while (reader.Read()) ids.Add(reader.GetInt64(0));
        return ids;
    }

    /// <summary>
    /// Posts on this device that the site deleted as a duplicate or inferior version of another post (their looked-up reason says so):
    /// the original file as downloaded, not a recovered copy, not a favorite and not already in the bin.
    /// </summary>
    public IReadOnlyList<long> LocalInferiorDeletedPosts()
    {
        using var connection = OpenAttached();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT d.Id
            FROM dev.Posts d
            JOIN srv.Posts p ON p.Id = d.Id AND p.IsDeleted = 1
            JOIN DeletionReasons r ON r.PostId = d.Id AND r.Kind = 'inferior'
            WHERE d.SavedAt IS NOT NULL AND d.Id > 0 AND d.Status IN (0, 1)
              AND NOT EXISTS (SELECT 1 FROM srv.PostsNotInExport k WHERE k.Id = d.Id)
              AND NOT EXISTS (SELECT 1 FROM Favorites f WHERE f.PostId = d.Id)
              AND NOT EXISTS (SELECT 1 FROM DeletedPosts x WHERE x.PostId = d.Id);
            """;
        using var reader = cmd.ExecuteReader();
        var ids = new List<long>();
        while (reader.Read()) ids.Add(reader.GetInt64(0));
        return ids;
    }

    /// <summary>
    /// Forgets the deletion "reasons" that were found to be none, so the posts are looked up again (a lookup that asked the wrong
    /// place answered "no reason" for them). Posts with a reason keep it.
    /// </summary>
    public int ForgetUnknownDeletionReasons()
    {
        using var connection = new SqliteConnection($"Data Source={_paths.AppDatabasePath}");
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM DeletionReasons WHERE Reason IS NULL;";
        return cmd.ExecuteNonQuery();
    }

    /// <summary>The remembered deletion reason of a post (null when none was found or it was not looked up yet).</summary>
    public string? GetDeletionReason(long postId)
    {
        using var connection = new SqliteConnection($"Data Source={_paths.AppDatabasePath}");
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT Reason FROM DeletionReasons WHERE PostId = $id;";
        cmd.Parameters.AddWithValue("$id", postId);
        return cmd.ExecuteScalar() as string;
    }

    /// <summary>Remembers the deletion reasons found (null for a post without one), with what each means for the skip setting.</summary>
    /// <returns>How many of them are inferior versions or low-effort edits.</returns>
    public int SaveDeletionReasons(IReadOnlyDictionary<long, string?> reasons)
    {
        var now = DateTimeOffset.UtcNow.ToString("o");
        var recognised = 0;
        using var connection = new SqliteConnection($"Data Source={_paths.AppDatabasePath}");
        connection.Open();
        using var transaction = connection.BeginTransaction();
        foreach (var (id, reason) in reasons)
        {
            var kind = DeletionReasons.StoredKind(DeletionReasons.Classify(reason));
            if (kind is not null) recognised++;
            using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = """
                INSERT INTO DeletionReasons (PostId, Reason, Kind, CheckedAt) VALUES ($id, $reason, $kind, $now)
                ON CONFLICT(PostId) DO UPDATE SET Reason = $reason, Kind = $kind, CheckedAt = $now;
                """;
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$reason", (object?)reason ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$kind", (object?)kind ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", now);
            cmd.ExecuteNonQuery();
        }
        transaction.Commit();
        return recognised;
    }

    /// <summary>How many posts looked up so far were deleted as an inferior version, and how many as a low-effort edit.</summary>
    public (int Inferior, int LowEffortEdits) CountRecognisedDeletions()
    {
        using var connection = new SqliteConnection($"Data Source={_paths.AppDatabasePath}");
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(SUM(Kind = 'inferior'), 0), COALESCE(SUM(Kind = 'edit'), 0) FROM DeletionReasons;";
        using var reader = cmd.ExecuteReader();
        reader.Read();
        return (reader.GetInt32(0), reader.GetInt32(1));
    }

    public CatalogPost? GetCatalogPost(long id)
    {
        using var connection = new SqliteConnection($"Data Source={_paths.ServerDatabasePath};Mode=ReadOnly");
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT Id, Md5, FileExt, IsDeleted, Rating, Score, ImageWidth, ImageHeight, FileSize,
                   CreatedAt, UpdatedAt, TagString, Description, Duration, ParentId, Source, FavCount,
                   EXISTS (SELECT 1 FROM PostsNotInExport k WHERE k.Id = Posts.Id)
            FROM Posts WHERE Id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", id);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;

        return new CatalogPost(
            reader.GetInt64(0),
            reader.IsDBNull(1) ? "" : reader.GetString(1),
            reader.IsDBNull(2) ? "" : reader.GetString(2),
            reader.GetInt32(3) != 0,
            reader.GetInt32(4),
            reader.GetInt32(5),
            reader.IsDBNull(6) ? null : reader.GetInt32(6),
            reader.IsDBNull(7) ? null : reader.GetInt32(7),
            reader.IsDBNull(8) ? null : reader.GetInt64(8),
            reader.GetString(9),
            reader.GetString(10),
            reader.IsDBNull(11) ? "" : reader.GetString(11),
            reader.IsDBNull(12) ? null : reader.GetString(12),
            reader.IsDBNull(13) ? null : reader.GetDouble(13),
            reader.IsDBNull(14) ? null : reader.GetInt64(14),
            reader.IsDBNull(15) ? null : reader.GetString(15),
            reader.IsDBNull(16) ? 0 : reader.GetInt32(16),
            reader.GetInt32(17) != 0);
    }

    /// <summary>
    /// Records that the file is on disk: the post enters device.sqlite (the source of truth, also for the daily count)
    /// and any retry bookkeeping is cleared. Saving again updates the post in place: the original SavedAt, an earlier RestoredFrom, and
    /// everything the sync or the user added since (Source, an ExpungedAt mark) stay as they are; a post the catalog says is expunged is marked. A crash between the two steps is harmless: the post counts as saved, and
    /// the leftover retry row is ignored because saved posts are never pending.
    /// </summary>
    public void MarkSaved(CatalogPost post, LocalPostStatus status, string? restoredFrom = null)
    {
        var now = DateTimeOffset.UtcNow.ToString("o");

        using (var device = new SqliteConnection($"Data Source={_paths.DeviceDatabasePath}"))
        {
            device.Open();
            using var cmd = device.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Posts
                    (Id, CreatedAt, UpdatedAt, Md5, Rating, Score, ImageWidth, ImageHeight, FileSize, FileExt,
                     TagString, Description, Duration, ParentId, SavedAt, Status, RestoredFrom, FavCount, IsDeleted, ExpungedAt)
                VALUES
                    ($id, $created, $updated, $md5, $rating, $score, $width, $height, $size, $ext,
                     $tags, $description, $duration, $parent, $saved, $status, $from, $favs, $deleted, $expunged)
                ON CONFLICT (Id) DO UPDATE SET
                    CreatedAt = excluded.CreatedAt, UpdatedAt = excluded.UpdatedAt, Md5 = excluded.Md5, Rating = excluded.Rating,
                    Score = excluded.Score, ImageWidth = excluded.ImageWidth, ImageHeight = excluded.ImageHeight,
                    FileSize = excluded.FileSize, FileExt = excluded.FileExt, TagString = excluded.TagString,
                    Description = excluded.Description, Duration = excluded.Duration, ParentId = excluded.ParentId,
                    SavedAt = COALESCE(Posts.SavedAt, excluded.SavedAt), Status = excluded.Status,
                    RestoredFrom = COALESCE(excluded.RestoredFrom, Posts.RestoredFrom),
                    FavCount = excluded.FavCount, IsDeleted = excluded.IsDeleted,
                    ExpungedAt = COALESCE(Posts.ExpungedAt, excluded.ExpungedAt);
                """;
            cmd.Parameters.AddWithValue("$id", post.Id);
            cmd.Parameters.AddWithValue("$created", post.CreatedAt);
            cmd.Parameters.AddWithValue("$updated", post.UpdatedAt);
            cmd.Parameters.AddWithValue("$md5", post.Md5);
            cmd.Parameters.AddWithValue("$rating", post.Rating);
            cmd.Parameters.AddWithValue("$score", post.Score);
            cmd.Parameters.AddWithValue("$width", (object?)post.Width ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$height", (object?)post.Height ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$size", (object?)post.FileSize ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$ext", post.Ext);
            cmd.Parameters.AddWithValue("$tags", post.TagString);
            cmd.Parameters.AddWithValue("$description", (object?)post.Description ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$duration", (object?)post.Duration ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$parent", (object?)post.ParentId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$saved", now);
            cmd.Parameters.AddWithValue("$status", (int)status);
            cmd.Parameters.AddWithValue("$from", (object?)restoredFrom ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$favs", post.FavCount);
            cmd.Parameters.AddWithValue("$deleted", post.IsDeleted ? 1 : 0);
            // A post the catalog keeps although the export no longer lists it is expunged from the moment it is saved; waiting for the next
            // sync would show it as an ordinary post for a day. An existing mark stays, and the sync clears it if the post is listed again.
            cmd.Parameters.AddWithValue("$expunged", post.Expunged ? now : DBNull.Value);
            cmd.ExecuteNonQuery();
        }

        using var app = new SqliteConnection($"Data Source={_paths.AppDatabasePath}");
        app.Open();
        using var transaction = app.BeginTransaction();
        using (var log = app.CreateCommand())
        {
            log.Transaction = transaction;
            log.CommandText = "INSERT INTO DownloadLog (PostId, At, Status) VALUES ($id, $at, $status);";
            log.Parameters.AddWithValue("$id", post.Id);
            log.Parameters.AddWithValue("$at", now);
            log.Parameters.AddWithValue("$status", (int)status);
            log.ExecuteNonQuery();
        }
        using (var clear = app.CreateCommand())
        {
            clear.Transaction = transaction;
            clear.CommandText = "DELETE FROM DownloadAttempts WHERE PostId = $id;";
            clear.Parameters.AddWithValue("$id", post.Id);
            clear.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    /// <summary>Puts a post off until <paramref name="until"/> without counting an attempt (the archive asked us to slow down).</summary>
    public void Defer(long postId, DateTimeOffset until, string reason)
    {
        var now = DateTimeOffset.UtcNow;
        using var connection = new SqliteConnection($"Data Source={_paths.AppDatabasePath}");
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO DownloadAttempts (PostId, Attempts, LastAttemptAt, NextAttemptAt, LastError)
            VALUES ($id, 0, $now, $next, $error)
            ON CONFLICT(PostId) DO UPDATE SET LastAttemptAt = $now, NextAttemptAt = $next, LastError = $error;
            """;
        cmd.Parameters.AddWithValue("$id", postId);
        cmd.Parameters.AddWithValue("$now", now.ToString("o"));
        cmd.Parameters.AddWithValue("$next", until.ToString("o"));
        cmd.Parameters.AddWithValue("$error", reason);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Notes a failed attempt and when the post may be tried again.</summary>
    public void RecordFailure(long postId, string error, TimeSpan retryAfter)
    {
        var now = DateTimeOffset.UtcNow;
        using var connection = new SqliteConnection($"Data Source={_paths.AppDatabasePath}");
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO DownloadAttempts (PostId, Attempts, LastAttemptAt, NextAttemptAt, LastError)
            VALUES ($id, 1, $now, $next, $error)
            ON CONFLICT(PostId) DO UPDATE SET
                Attempts = Attempts + 1, LastAttemptAt = $now, NextAttemptAt = $next, LastError = $error;
            """;
        cmd.Parameters.AddWithValue("$id", postId);
        cmd.Parameters.AddWithValue("$now", now.ToString("o"));
        cmd.Parameters.AddWithValue("$next", (now + retryAfter).ToString("o"));
        cmd.Parameters.AddWithValue("$error", error);
        cmd.ExecuteNonQuery();
    }

    // Not lost, and still wanted: a post no watch matches any more (its artist was removed) is never tried again, so its old failure is no problem.
    private const string NotLost = "COALESCE(LastError, '') NOT LIKE 'Deleted on % and not found%' AND COALESCE(LastError, '') NOT LIKE 'The catalog has no file%' AND PostId IN (SELECT PostId FROM WatchMatches)";

    /// <summary>
    /// Forgets the "lost" verdict (and the put-off) of posts the export says are not deleted: older versions took a missing file for a
    /// deletion, but a replaced post only has a new md5, which the site's API names. Those posts are fetched again.
    /// </summary>
    /// <returns>How many posts will be tried again.</returns>
    public int ForgetLostThatAreLive()
    {
        using var connection = OpenAttached();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            DELETE FROM DownloadAttempts
            WHERE (LastError LIKE 'Deleted on % and not found%' OR LastError LIKE 'The file is gone%')
              AND PostId IN (SELECT Id FROM srv.Posts WHERE IsDeleted = 0);
            """;
        return cmd.ExecuteNonQuery();
    }

    /// <summary>Posts that are lost for good: deleted on the site and found nowhere.</summary>
    public int CountLost()
    {
        using var connection = new SqliteConnection($"Data Source={_paths.AppDatabasePath}");
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM DownloadAttempts WHERE LastError LIKE 'Deleted on % and not found%' OR LastError LIKE 'The catalog has no file%';";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    /// <summary>Posts the downloader failed to fetch or is waiting on (not the lost ones), newest attempt first.</summary>
    public IReadOnlyList<DownloadProblem> GetProblems(int limit)
    {
        using var connection = new SqliteConnection($"Data Source={_paths.AppDatabasePath}");
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT PostId, Attempts, LastAttemptAt, NextAttemptAt, LastError
            FROM DownloadAttempts WHERE {NotLost} ORDER BY LastAttemptAt DESC LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", limit);
        using var reader = cmd.ExecuteReader();
        var problems = new List<DownloadProblem>();
        while (reader.Read())
            problems.Add(new DownloadProblem(reader.GetInt64(0), reader.GetInt32(1), DateTimeOffset.Parse(reader.GetString(2)),
                DateTimeOffset.Parse(reader.GetString(3)), reader.IsDBNull(4) ? "" : reader.GetString(4)));
        return problems;
    }

    public int CountProblems()
    {
        using var connection = new SqliteConnection($"Data Source={_paths.AppDatabasePath}");
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM DownloadAttempts WHERE {NotLost};";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public int AttemptsSoFar(long postId)
    {
        using var connection = new SqliteConnection($"Data Source={_paths.AppDatabasePath}");
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT Attempts FROM DownloadAttempts WHERE PostId = $id;";
        cmd.Parameters.AddWithValue("$id", postId);
        return cmd.ExecuteScalar() is long attempts ? (int)attempts : 0;
    }

    /// <summary>Files obtained since 00:00 UTC today. Counted from device.sqlite, the record of what is actually saved, so a crash cannot skew it.</summary>
    public int SavedToday()
    {
        var midnight = new DateTimeOffset(DateTimeOffset.UtcNow.Date, TimeSpan.Zero).ToString("o");
        using var connection = new SqliteConnection($"Data Source={_paths.DeviceDatabasePath}");
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM Posts WHERE SavedAt >= $midnight;";
        cmd.Parameters.AddWithValue("$midnight", midnight);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    // The app database with device.sqlite attached as "dev". Not pooled: a pooled connection would keep the attachment.
    private SqliteConnection OpenAttached()
    {
        var connection = new SqliteConnection($"Data Source={_paths.AppDatabasePath};Pooling=False");
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"ATTACH DATABASE '{_paths.DeviceDatabasePath.Replace("'", "''")}' AS dev;";
        cmd.ExecuteNonQuery();
        cmd.CommandText = $"ATTACH DATABASE '{_paths.ServerDatabasePath.Replace("'", "''")}' AS srv;";
        cmd.ExecuteNonQuery();
        return connection;
    }
}

public sealed record DownloadProblem(long PostId, int Attempts, DateTimeOffset LastAttemptAt, DateTimeOffset NextAttemptAt, string Error);
