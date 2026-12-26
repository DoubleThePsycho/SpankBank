using Microsoft.Data.Sqlite;

namespace SpankBank.Data.Downloads;

/// <summary>A local post whose file the catalog now names differently (the site replaced it after it was downloaded).</summary>
public sealed record DriftedPost(long PostId, string Md5, string Ext, int? Width, int? Height, long? FileSize);

/// <summary>
/// When e621 replaces a post's file, the catalog's md5 changes but the file on this device stays the one that was downloaded. The new
/// file is fetched and recorded as an <see cref="ExtraFile"/> of the post, so nothing is lost and the post page can show both. The
/// post's own file (and md5) is left as it is.
/// </summary>
public sealed class ReplacementFiles
{
    public const string Label = "Replacement";

    private static readonly TimeSpan GoneRetry = TimeSpan.FromDays(7);
    private static readonly TimeSpan FailedRetry = TimeSpan.FromHours(6);

    private readonly DatabasePaths _paths;
    private readonly ExtraFilesStore _extras;

    public ReplacementFiles(DatabasePaths paths)
    {
        _paths = paths;
        _extras = new ExtraFilesStore(paths);
    }

    /// <summary>Local posts of the site whose catalog md5 is not their own file and not recorded as an extra file, and not waiting out a failed attempt.</summary>
    public IReadOnlyList<DriftedPost> FindDrifted(int limit = 500)
    {
        using var connection = new SqliteConnection($"Data Source={_paths.DeviceDatabasePath};Pooling=False");
        connection.Open();
        using (var attach = connection.CreateCommand())
        {
            attach.CommandText = $"ATTACH DATABASE '{_paths.ServerDatabasePath.Replace("'", "''")}' AS srv; ATTACH DATABASE '{_paths.AppDatabasePath.Replace("'", "''")}' AS app;";
            attach.ExecuteNonQuery();
        }

        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT s.Id, s.Md5, s.FileExt, s.ImageWidth, s.ImageHeight, s.FileSize
            FROM Posts d JOIN srv.Posts s ON s.Id = d.Id
            WHERE d.SavedAt IS NOT NULL AND d.Id > 0
              AND s.Md5 IS NOT NULL AND LENGTH(s.Md5) = 32 AND s.FileExt IS NOT NULL AND s.FileExt <> ''
              AND s.IsDeleted = 0
              AND NOT EXISTS (SELECT 1 FROM srv.PostsNotInExport k WHERE k.Id = d.Id)
              AND d.Md5 IS NOT s.Md5 COLLATE NOCASE
              AND NOT EXISTS (SELECT 1 FROM app.PostExtraFiles x WHERE x.PostId = d.Id AND x.Md5 = s.Md5 COLLATE NOCASE)
              AND NOT EXISTS (SELECT 1 FROM app.ReplacementMisses m WHERE m.PostId = d.Id AND m.Md5 = s.Md5 COLLATE NOCASE AND m.RetryAt > $now)
            ORDER BY s.Id
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("o"));
        cmd.Parameters.AddWithValue("$limit", limit);
        using var reader = cmd.ExecuteReader();
        var posts = new List<DriftedPost>();
        while (reader.Read())
            posts.Add(new DriftedPost(reader.GetInt64(0), reader.GetString(1).ToLowerInvariant(), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetInt32(3), reader.IsDBNull(4) ? null : reader.GetInt32(4), reader.IsDBNull(5) ? null : reader.GetInt64(5)));
        return posts;
    }

    /// <summary>Fetches and records the new file of every drifted post (up to <paramref name="limit"/>). Returns how many files were recorded.</summary>
    public async Task<int> SyncAsync(Func<DriftedPost, CancellationToken, Task<FetchOutcome>> fetch, CancellationToken cancellationToken, int limit = 500, Action<string>? log = null)
    {
        var recorded = 0;
        foreach (var post in FindDrifted(limit))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var outcome = await fetch(post, cancellationToken);
            switch (outcome.Result)
            {
                case FetchResult.Downloaded:
                    _extras.Attach(new ExtraFile(post.Md5, post.Ext, post.Width, post.Height, post.FileSize, Source: null, Label), [post.PostId]);
                    ClearMiss(post);
                    recorded++;
                    log?.Invoke($"Post #{post.PostId}: recorded the replacement file {post.Md5}.");
                    break;
                case FetchResult.Deferred:
                    return recorded; // the site asked us to slow down
                default:
                    RecordMiss(post, outcome.Detail, outcome.Result == FetchResult.NotAvailable ? GoneRetry : FailedRetry);
                    log?.Invoke($"Post #{post.PostId}: the replacement file {post.Md5} could not be fetched ({outcome.Detail}).");
                    break;
            }
        }
        return recorded;
    }

    private void RecordMiss(DriftedPost post, string error, TimeSpan retryAfter)
    {
        using var connection = OpenApp();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO ReplacementMisses (PostId, Md5, Attempts, RetryAt, LastError) VALUES ($post, $md5, 1, $retry, $error)
            ON CONFLICT(PostId, Md5) DO UPDATE SET Attempts = Attempts + 1, RetryAt = $retry, LastError = $error;
            """;
        cmd.Parameters.AddWithValue("$post", post.PostId);
        cmd.Parameters.AddWithValue("$md5", post.Md5);
        cmd.Parameters.AddWithValue("$retry", (DateTimeOffset.UtcNow + retryAfter).ToString("o"));
        cmd.Parameters.AddWithValue("$error", error);
        cmd.ExecuteNonQuery();
    }

    private void ClearMiss(DriftedPost post)
    {
        using var connection = OpenApp();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM ReplacementMisses WHERE PostId = $post AND Md5 = $md5;";
        cmd.Parameters.AddWithValue("$post", post.PostId);
        cmd.Parameters.AddWithValue("$md5", post.Md5);
        cmd.ExecuteNonQuery();
    }

    private SqliteConnection OpenApp()
    {
        var connection = new SqliteConnection($"Data Source={_paths.AppDatabasePath}");
        connection.Open();
        return connection;
    }
}
