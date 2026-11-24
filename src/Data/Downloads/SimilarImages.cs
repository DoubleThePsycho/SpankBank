using Microsoft.Data.Sqlite;

namespace SpankBank.Data.Downloads;

/// <summary>A downloaded post holding a picture that is similar to an uploaded one. <paramref name="Md5"/> is the matching file (the post's own, or an extra file).</summary>
public sealed record SimilarPost(long PostId, int Distance, string Md5, string Ext, int? Width, int? Height, bool IsExtra);

/// <summary>
/// "Similar": keeps a picture hash (<see cref="ImageHash"/>) for every image file on this device and finds the ones near the hash of an
/// uploaded file. The worker fills the table (<see cref="IndexMissing"/>, from the small previews, so a pass over the whole library is
/// cheap); the web app asks <see cref="Find"/>, which compares against all hashes held in memory (a quarter of a million 64-bit numbers
/// take a few milliseconds).
/// </summary>
public sealed class SimilarImages
{
    private static readonly string[] HashableExtensions = ["jpg", "png", "gif", "webp"];
    private static readonly TimeSpan CacheLife = TimeSpan.FromSeconds(60);

    private readonly DatabasePaths _paths;
    private readonly object _gate = new();
    private (string Md5, long Hash)[] _cache = [];
    private DateTime _cachedAt = DateTime.MinValue;

    public SimilarImages(DatabasePaths paths) => _paths = paths;

    public static bool CanHash(string? ext) => ext is not null && HashableExtensions.Contains(ext.ToLowerInvariant());

    // ------------------------------------------------------------------ the worker: fill the table

    /// <summary>
    /// Hashes the image files that have no hash yet (up to <paramref name="limit"/> per call). The preview is used when there is one, the
    /// original otherwise. A file that is not on disk is left for a later pass; one that cannot be read as an image is recorded without a
    /// hash so it is not tried again. Returns how many rows were written.
    /// </summary>
    public int IndexMissing(string mediaRoot, int limit, CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(mediaRoot)) throw new DirectoryNotFoundException($"The media folder {mediaRoot} is not there.");

        using var connection = OpenDevice(write: true);
        var skipped = new HashSet<string>(StringComparer.Ordinal);
        var written = 0;
        while (written + skipped.Count < limit)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batch = NextMissing(connection, Math.Min(500, limit - written), skipped);
            if (batch.Count == 0) break;

            using var transaction = connection.BeginTransaction();
            foreach (var (md5, ext) in batch)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = MediaPaths.Preview(mediaRoot, md5);
                if (!File.Exists(path)) path = MediaPaths.Original(mediaRoot, md5, ext);
                if (!File.Exists(path)) { skipped.Add(md5); continue; }

                var hash = ImageHash.Compute(path);
                using var cmd = connection.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandText = "INSERT OR REPLACE INTO ImageHashes (Md5, Hash) VALUES ($md5, $hash);";
                cmd.Parameters.AddWithValue("$md5", md5);
                cmd.Parameters.AddWithValue("$hash", hash is { } h ? h : DBNull.Value);
                cmd.ExecuteNonQuery();
                written++;
            }
            transaction.Commit();
        }
        return written;
    }

    private static List<(string Md5, string Ext)> NextMissing(SqliteConnection connection, int count, HashSet<string> skipped)
    {
        using var cmd = connection.CreateCommand();
        // Posts that are on the device (not binned) and extra files, minus what already has a row.
        cmd.CommandText = $"""
            SELECT Md5, Ext FROM (
                SELECT LOWER(d.Md5) AS Md5, LOWER(d.FileExt) AS Ext FROM Posts d
                WHERE d.SavedAt IS NOT NULL AND d.Md5 IS NOT NULL AND LENGTH(d.Md5) = 32 AND LOWER(d.FileExt) IN ({ExtensionList()})
                UNION
                SELECT LOWER(e.Md5), LOWER(e.Ext) FROM app.ExtraFiles e
                WHERE LENGTH(e.Md5) = 32 AND LOWER(e.Ext) IN ({ExtensionList()})
            ) f
            WHERE NOT EXISTS (SELECT 1 FROM main.ImageHashes h WHERE h.Md5 = f.Md5)
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", count + skipped.Count);
        using var reader = cmd.ExecuteReader();
        var rows = new List<(string, string)>();
        while (reader.Read())
        {
            var md5 = reader.GetString(0);
            if (!skipped.Contains(md5)) rows.Add((md5, reader.GetString(1)));
        }
        return rows;
    }

    private static string ExtensionList() => string.Join(",", HashableExtensions.Select(e => $"'{e}'"));

    // ------------------------------------------------------------------ the web app: look up

    /// <summary>
    /// The downloaded posts whose pictures are within <paramref name="maxDistance"/> bits of <paramref name="hash"/>, nearest first, one
    /// entry per post. <paramref name="excludeMd5"/> (the uploaded file itself, if it happens to be known) is left out.
    /// </summary>
    public IReadOnlyList<SimilarPost> Find(long hash, int limit = 6, int maxDistance = ImageHash.DefaultMaxDistance, string? excludeMd5 = null)
    {
        if (!ImageHash.HasDetail(hash)) return [];

        var near = Hashes()
            .Select(h => (h.Md5, Distance: ImageHash.Distance(hash, h.Hash)))
            .Where(h => h.Distance <= maxDistance && !string.Equals(h.Md5, excludeMd5, StringComparison.OrdinalIgnoreCase))
            .OrderBy(h => h.Distance).ThenBy(h => h.Md5, StringComparer.Ordinal)
            .Take(60)
            .ToList();
        if (near.Count == 0) return [];

        var distances = near.ToDictionary(n => n.Md5, n => n.Distance, StringComparer.Ordinal);
        var found = new List<SimilarPost>();
        using var connection = OpenDevice(write: false);
        using var cmd = connection.CreateCommand();
        var names = near.Select((_, i) => $"$m{i}").ToList();
        for (var i = 0; i < near.Count; i++) cmd.Parameters.AddWithValue(names[i], near[i].Md5);
        var inList = string.Join(",", names);
        // A post's own file, and the posts an extra file is attached to.
        cmd.CommandText = $"""
            SELECT d.Id, LOWER(d.Md5), d.FileExt, d.ImageWidth, d.ImageHeight, 0 FROM Posts d
              WHERE d.SavedAt IS NOT NULL AND LOWER(d.Md5) IN ({inList})
            UNION ALL
            SELECT d.Id, LOWER(x.Md5), e.Ext, e.Width, e.Height, 1 FROM app.PostExtraFiles x
              JOIN app.ExtraFiles e ON e.Md5 = x.Md5
              JOIN Posts d ON d.Id = x.PostId AND d.SavedAt IS NOT NULL
              WHERE LOWER(x.Md5) IN ({inList});
            """;
        using (var reader = cmd.ExecuteReader())
            while (reader.Read())
            {
                var md5 = reader.GetString(1);
                found.Add(new SimilarPost(reader.GetInt64(0), distances[md5], md5, reader.IsDBNull(2) ? "" : reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetInt32(3), reader.IsDBNull(4) ? null : reader.GetInt32(4), reader.GetInt32(5) == 1));
            }

        // One entry per post: its nearest file.
        return found.OrderBy(f => f.Distance).ThenBy(f => f.IsExtra).ThenBy(f => Math.Abs(f.PostId))
            .GroupBy(f => f.PostId).Select(g => g.First())
            .OrderBy(f => f.Distance).ThenBy(f => Math.Abs(f.PostId))
            .Take(limit).ToList();
    }

    private (string Md5, long Hash)[] Hashes()
    {
        lock (_gate)
        {
            if (DateTime.UtcNow - _cachedAt < CacheLife) return _cache;

            using var connection = OpenDevice(write: false);
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT Md5, Hash FROM ImageHashes WHERE Hash IS NOT NULL;";
            using var reader = cmd.ExecuteReader();
            var list = new List<(string, long)>();
            while (reader.Read())
            {
                var hash = reader.GetInt64(1);
                if (ImageHash.HasDetail(hash)) list.Add((reader.GetString(0), hash));
            }
            _cache = [.. list];
            _cachedAt = DateTime.UtcNow;
            return _cache;
        }
    }

    /// <summary>How many files have a hash (what the similar lookup can find); the web app uses it to say the index is still being built.</summary>
    public int IndexedCount() => Hashes().Length;

    private SqliteConnection OpenDevice(bool write)
    {
        var connection = new SqliteConnection($"Data Source={_paths.DeviceDatabasePath};Pooling=False" + (write ? "" : ";Mode=ReadOnly"));
        connection.Open();
        using var attach = connection.CreateCommand();
        attach.CommandText = $"ATTACH DATABASE '{_paths.AppDatabasePath.Replace("'", "''")}' AS app;";
        attach.ExecuteNonQuery();
        using var busy = connection.CreateCommand();
        busy.CommandText = "PRAGMA busy_timeout = 10000;";
        busy.ExecuteNonQuery();
        return connection;
    }
}
