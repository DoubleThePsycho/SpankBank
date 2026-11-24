using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using SkiaSharp;
using SpankBank.Core.Models;

namespace SpankBank.Data.Downloads;

/// <summary>One row of <c>CustomUploads</c>: a file the user added as a post that is not on the site.</summary>
public sealed record CustomUpload(long Id, string StagedPath, string Ext, long FileSize, string? FileName, int Rating, string Tags,
    string? Source, long? ParentId, long? PostId, string? Error, int Kind = 0, string? Label = null)
{
    /// <summary>The file is added to existing posts as an extra file instead of becoming a post (<see cref="CustomPostStore.KindAttach"/>).</summary>
    public bool IsAttach => Kind == CustomPostStore.KindAttach;
}

/// <summary>A post that already holds the same file. <paramref name="IsLocal"/>: it is on this device; otherwise only in the catalog.
/// <paramref name="IsExtra"/>: the file is an extra file of that post, not its own.</summary>
public sealed record DuplicateOf(long PostId, bool IsLocal, bool IsExtra = false);

/// <summary>What the upload form copies from the post a new file is a version of.</summary>
public sealed record ParentInfo(long Id, string Tags, int Rating, string? Source, int? Width, int? Height, string? Md5, string? Ext, bool IsLocal);

/// <summary>
/// Posts the user adds themselves, for content that is not on the site (an artist's paid or off-site work). Like
/// <see cref="LocalImportStore"/>, the web app only stages the file under <see cref="SpankBankPaths.UploadsDir"/> and queues a row; the
/// worker files it under the media root (same md5 layout as everything else) and inserts the post into device.sqlite with the next
/// negative id, so it can never clash with a catalog id. Such a post is <see cref="LocalPostStatus.Custom"/>, belongs to no watch, and
/// may point at an existing post as its parent (the higher-resolution version of it).
/// </summary>
public sealed class CustomPostStore
{
    /// <summary>Staged files are named <c>custom-&lt;guid&gt;.&lt;ext&gt;</c>; the name is the token the page and the commit call share.</summary>
    public const string FilePrefix = "custom-";

    private static readonly Regex TokenPattern = new(@"^custom-[0-9a-f]{32}\.[a-z0-9]{2,4}$", RegexOptions.Compiled);
    private static readonly TimeSpan StagedKeep = TimeSpan.FromDays(1);
    private static readonly TimeSpan DoneKeep = TimeSpan.FromDays(1);

    public const int KindPost = 0;
    public const int KindAttach = 1;

    private readonly DatabasePaths _paths;
    private readonly DownloadStore _store;
    private readonly ExtraFilesStore _extras;

    public CustomPostStore(DatabasePaths paths, DownloadStore store)
    {
        _paths = paths;
        _store = store;
        _extras = new ExtraFilesStore(paths);
    }

    public static bool IsToken(string? token) => token is not null && TokenPattern.IsMatch(token);

    public static string NewToken(string ext) => $"{FilePrefix}{Guid.NewGuid():N}.{ext}";

    public static string StagedPath(string token) => Path.Combine(SpankBankPaths.Current.UploadsDir, token);

    /// <summary>Lower-case, one of each, sorted, separated by single spaces. Anything that is not a plain tag name is left for the catalog check to refuse.</summary>
    public static string NormalizeTags(string? text)
        => string.Join(' ', (text ?? "").ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Distinct().Order(StringComparer.Ordinal));

    // ------------------------------------------------------------------ web side

    public long Queue(string stagedPath, string ext, long size, string? fileName, int rating, string tags, string? source, long? parentId,
        IReadOnlyCollection<long>? related = null)
    {
        using var connection = OpenApp();
        using var transaction = connection.BeginTransaction();
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO CustomUploads (StagedPath, Ext, FileSize, FileName, Rating, Tags, Source, ParentId, AddedAt)
            VALUES ($path, $ext, $size, $name, $rating, $tags, $source, $parent, $now);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("$path", stagedPath);
        cmd.Parameters.AddWithValue("$ext", ext);
        cmd.Parameters.AddWithValue("$size", size);
        cmd.Parameters.AddWithValue("$name", (object?)fileName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$rating", Math.Clamp(rating, 0, 2));
        cmd.Parameters.AddWithValue("$tags", NormalizeTags(tags));
        cmd.Parameters.AddWithValue("$source", string.IsNullOrWhiteSpace(source) ? DBNull.Value : source.Trim());
        cmd.Parameters.AddWithValue("$parent", (object?)parentId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("o"));
        var id = Convert.ToInt64(cmd.ExecuteScalar());

        foreach (var relatedId in (related ?? []).Distinct())
        {
            using var link = connection.CreateCommand();
            link.Transaction = transaction;
            link.CommandText = "INSERT OR IGNORE INTO CustomUploadLinks (UploadId, RelatedId) VALUES ($upload, $related);";
            link.Parameters.AddWithValue("$upload", id);
            link.Parameters.AddWithValue("$related", relatedId);
            link.ExecuteNonQuery();
        }
        transaction.Commit();
        return id;
    }

    /// <summary>Queues a file to be added to existing posts as an extra file (they keep their own file and their tags).</summary>
    public long QueueAttach(string stagedPath, string ext, long size, string? source, string? label, IReadOnlyCollection<long> postIds)
    {
        using var connection = OpenApp();
        using var transaction = connection.BeginTransaction();
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO CustomUploads (StagedPath, Ext, FileSize, Rating, Tags, Source, Label, Kind, AddedAt)
            VALUES ($path, $ext, $size, 0, '', $source, $label, 1, $now);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("$path", stagedPath);
        cmd.Parameters.AddWithValue("$ext", ext);
        cmd.Parameters.AddWithValue("$size", size);
        cmd.Parameters.AddWithValue("$source", string.IsNullOrWhiteSpace(source) ? DBNull.Value : source.Trim());
        cmd.Parameters.AddWithValue("$label", string.IsNullOrWhiteSpace(label) ? DBNull.Value : label.Trim());
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("o"));
        var id = Convert.ToInt64(cmd.ExecuteScalar());

        foreach (var postId in postIds.Distinct())
        {
            using var link = connection.CreateCommand();
            link.Transaction = transaction;
            link.CommandText = "INSERT OR IGNORE INTO CustomUploadLinks (UploadId, RelatedId) VALUES ($upload, $post);";
            link.Parameters.AddWithValue("$upload", id);
            link.Parameters.AddWithValue("$post", postId);
            link.ExecuteNonQuery();
        }
        transaction.Commit();
        return id;
    }

    /// <summary>The posts an upload was queued for (what it is related to, or the posts it is attached to).</summary>
    public IReadOnlyList<long> GetLinks(long uploadId)
    {
        using var connection = OpenApp();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT RelatedId FROM CustomUploadLinks WHERE UploadId = $id ORDER BY RelatedId;";
        cmd.Parameters.AddWithValue("$id", uploadId);
        using var reader = cmd.ExecuteReader();
        var ids = new List<long>();
        while (reader.Read()) ids.Add(reader.GetInt64(0));
        return ids;
    }

    public IReadOnlyList<CustomUpload> Get(IReadOnlyCollection<long> ids)
    {
        if (ids.Count == 0) return [];
        using var connection = OpenApp();
        using var cmd = connection.CreateCommand();
        var names = ids.Select((_, i) => $"$i{i}").ToList();
        cmd.CommandText = $"{Select} WHERE Id IN ({string.Join(", ", names)}) ORDER BY Id;";
        var index = 0;
        foreach (var id in ids) cmd.Parameters.AddWithValue(names[index++], id);
        return Read(cmd);
    }

    /// <summary>The post that already holds a file with this md5, on this device first, then in the catalog.</summary>
    public DuplicateOf? FindDuplicate(string md5)
    {
        using (var device = new SqliteConnection($"Data Source={_paths.DeviceDatabasePath};Mode=ReadOnly"))
        {
            device.Open();
            using var cmd = device.CreateCommand();
            cmd.CommandText = "SELECT Id FROM Posts WHERE Md5 = $md5 AND SavedAt IS NOT NULL LIMIT 1;";
            cmd.Parameters.AddWithValue("$md5", md5);
            if (cmd.ExecuteScalar() is long local) return new DuplicateOf(local, IsLocal: true);
        }

        using var server = new SqliteConnection($"Data Source={_paths.ServerDatabasePath};Mode=ReadOnly");
        server.Open();
        using var catalog = server.CreateCommand();
        catalog.CommandText = "SELECT Id FROM Posts WHERE Md5 = $md5 LIMIT 1;";
        catalog.Parameters.AddWithValue("$md5", md5);
        if (catalog.ExecuteScalar() is long online) return new DuplicateOf(online, IsLocal: false);

        return _extras.PostsOf(md5) is { Count: > 0 } attached ? new DuplicateOf(attached[0], IsLocal: true, IsExtra: true) : null;
    }

    /// <summary>The posts that have a file (by md5) as an extra file.</summary>
    public IReadOnlyList<long> ExtraPostsOf(string md5) => _extras.PostsOf(md5);

    /// <summary>What to copy from a post a new file is a version of: the local copy if the device has it, else the catalog's. Null when neither knows the id.</summary>
    public ParentInfo? GetParent(long id)
    {
        using (var device = new SqliteConnection($"Data Source={_paths.DeviceDatabasePath};Mode=ReadOnly"))
        {
            device.Open();
            using var cmd = device.CreateCommand();
            cmd.CommandText = "SELECT TagString, Rating, Source, ImageWidth, ImageHeight, Md5, FileExt FROM Posts WHERE Id = $id AND SavedAt IS NOT NULL;";
            cmd.Parameters.AddWithValue("$id", id);
            using var reader = cmd.ExecuteReader();
            if (reader.Read())
            {
                var source = reader.IsDBNull(2) ? null : reader.GetString(2);
                // A post from the site keeps its sources in the catalog, not on the device.
                if (source is null && id > 0 && _store.GetCatalogPost(id) is { } online) source = online.Source;
                return new ParentInfo(id, reader.IsDBNull(0) ? "" : reader.GetString(0), reader.GetInt32(1), source,
                    reader.IsDBNull(3) ? null : reader.GetInt32(3), reader.IsDBNull(4) ? null : reader.GetInt32(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6), IsLocal: true);
            }
        }

        if (id <= 0 || _store.GetCatalogPost(id) is not { } post) return null;
        return new ParentInfo(id, post.TagString, post.Rating, post.Source, post.Width, post.Height, post.Md5, post.Ext, IsLocal: false);
    }

    // ------------------------------------------------------------------ worker side

    /// <summary>Files every queued upload under <paramref name="mediaRoot"/> and inserts the posts (worker). Returns how many posts were added.</summary>
    public int Process(string mediaRoot)
    {
        var added = 0;
        foreach (var item in Pending())
        {
            try
            {
                if (!File.Exists(item.StagedPath)) { Fail(item.Id, "The uploaded file is gone."); continue; }

                var md5 = Md5Of(item.StagedPath);
                var duplicate = FindDuplicate(md5);
                // An extra file the user attaches again (to more posts) is fine; anything else that already exists is refused.
                if (duplicate is not null && !(item.IsAttach && duplicate.IsExtra))
                {
                    Fail(item.Id, duplicate.IsExtra ? $"Already attached to post #{duplicate.PostId} as an extra file."
                        : duplicate.IsLocal ? $"Already on this device as post #{duplicate.PostId}." : $"Already on the site as post #{duplicate.PostId}.");
                    File.Delete(item.StagedPath);
                    continue;
                }

                var destination = MediaPaths.Original(mediaRoot, md5, item.Ext);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                var part = destination + ".part"; // media may be another disk than the staging folder: copy, then rename into place
                File.Copy(item.StagedPath, part, overwrite: true);
                File.Move(part, destination, overwrite: true);

                var size = ImageSize(destination);
                MakePreview(destination, item.Ext, MediaPaths.Preview(mediaRoot, md5));

                if (item.IsAttach)
                {
                    var targets = GetLinks(item.Id).Where(IsLocalPost).ToList();
                    if (targets.Count == 0) { Fail(item.Id, "None of the posts is on this device."); File.Delete(item.StagedPath); continue; }
                    _extras.Attach(new ExtraFile(md5, item.Ext, size?.Width, size?.Height, item.FileSize, item.Source, item.Label), targets);
                    Done(item.Id, targets[0]);
                    File.Delete(item.StagedPath);
                    added++;
                    continue;
                }

                var postId = InsertPost(item, md5, size);
                LinkPost(item.Id, postId);
                Done(item.Id, postId);
                File.Delete(item.StagedPath);
                added++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Probably the disk (full, not mounted): leave the row alone so the next pass tries again.
                throw new IOException($"Could not file upload {item.Id}: {ex.Message}", ex);
            }
            catch (SqliteException ex)
            {
                Fail(item.Id, ex.Message);
            }
        }
        return added;
    }

    /// <summary>Removes finished rows after a day and staged files nobody queued (the user left the page) after a day.</summary>
    public void CleanUp()
    {
        var now = DateTimeOffset.UtcNow;
        using (var connection = OpenApp())
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "DELETE FROM CustomUploads WHERE (PostId IS NOT NULL OR Error IS NOT NULL) AND AddedAt < $before;";
            cmd.Parameters.AddWithValue("$before", (now - DoneKeep).ToString("o"));
            cmd.ExecuteNonQuery();
            using var links = connection.CreateCommand();
            links.CommandText = "DELETE FROM CustomUploadLinks WHERE UploadId NOT IN (SELECT Id FROM CustomUploads);";
            links.ExecuteNonQuery();
        }

        var folder = SpankBankPaths.Current.UploadsDir;
        if (!Directory.Exists(folder)) return;
        var queued = AllStagedPaths();
        foreach (var file in Directory.EnumerateFiles(folder, FilePrefix + "*"))
        {
            if (queued.Contains(file) || now - File.GetLastWriteTimeUtc(file) < StagedKeep) continue;
            try { File.Delete(file); } catch (IOException) { }
        }
    }

    // ------------------------------------------------------------------ internals

    private const string Select = "SELECT Id, StagedPath, Ext, FileSize, FileName, Rating, Tags, Source, ParentId, PostId, Error, Kind, Label FROM CustomUploads";

    private List<CustomUpload> Pending()
    {
        using var connection = OpenApp();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"{Select} WHERE PostId IS NULL AND Error IS NULL ORDER BY Id;";
        return Read(cmd);
    }

    private HashSet<string> AllStagedPaths()
    {
        using var connection = OpenApp();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT StagedPath FROM CustomUploads WHERE PostId IS NULL AND Error IS NULL;";
        using var reader = cmd.ExecuteReader();
        var paths = new HashSet<string>();
        while (reader.Read()) paths.Add(reader.GetString(0));
        return paths;
    }

    private static List<CustomUpload> Read(SqliteCommand cmd)
    {
        using var reader = cmd.ExecuteReader();
        var rows = new List<CustomUpload>();
        while (reader.Read())
            rows.Add(new CustomUpload(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3),
                reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetInt32(5), reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetInt64(8),
                reader.IsDBNull(9) ? null : reader.GetInt64(9), reader.IsDBNull(10) ? null : reader.GetString(10),
                reader.GetInt32(11), reader.IsDBNull(12) ? null : reader.GetString(12)));
        return rows;
    }

    /// <summary>Adds the post to device.sqlite under the next negative id. Only the worker writes here, so nothing else takes the id meanwhile.</summary>
    private long InsertPost(CustomUpload item, string md5, (int Width, int Height)? size)
    {
        var id = NextId();
        var now = DateTimeOffset.UtcNow.ToString("o");
        using var device = new SqliteConnection($"Data Source={_paths.DeviceDatabasePath}");
        device.Open();
        using var cmd = device.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Posts (Id, CreatedAt, UpdatedAt, Md5, Rating, Score, ImageWidth, ImageHeight, FileSize, FileExt,
                               TagString, ParentId, SavedAt, Status, Source, FavCount, IsDeleted)
            VALUES ($id, $now, $now, $md5, $rating, 0, $width, $height, $filesize, $ext, $tags, $parent, $now, $status, $source, 0, 0);
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$now", now);
        cmd.Parameters.AddWithValue("$md5", md5);
        cmd.Parameters.AddWithValue("$rating", item.Rating);
        cmd.Parameters.AddWithValue("$width", (object?)size?.Width ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$height", (object?)size?.Height ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$filesize", item.FileSize);
        cmd.Parameters.AddWithValue("$ext", item.Ext);
        cmd.Parameters.AddWithValue("$tags", item.Tags);
        cmd.Parameters.AddWithValue("$parent", (object?)item.ParentId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$status", (int)LocalPostStatus.Custom);
        cmd.Parameters.AddWithValue("$source", (object?)item.Source ?? DBNull.Value);
        cmd.ExecuteNonQuery();
        return id;
    }

    private bool IsLocalPost(long id)
    {
        using var device = new SqliteConnection($"Data Source={_paths.DeviceDatabasePath};Mode=ReadOnly");
        device.Open();
        using var cmd = device.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM Posts WHERE Id = $id AND SavedAt IS NOT NULL;";
        cmd.Parameters.AddWithValue("$id", id);
        return cmd.ExecuteScalar() is not null;
    }

    /// <summary>Copies the upload's related posts into device PostLinks, both directions. Safe to repeat.</summary>
    private void LinkPost(long uploadId, long postId)
    {
        var related = new List<long>();
        using (var app = OpenApp())
        {
            using var cmd = app.CreateCommand();
            cmd.CommandText = "SELECT RelatedId FROM CustomUploadLinks WHERE UploadId = $id;";
            cmd.Parameters.AddWithValue("$id", uploadId);
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) related.Add(reader.GetInt64(0));
        }
        if (related.Count == 0) return;

        using var device = new SqliteConnection($"Data Source={_paths.DeviceDatabasePath}");
        device.Open();
        using var transaction = device.BeginTransaction();
        foreach (var relatedId in related.Where(r => r != postId))
        {
            using var cmd = device.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = "INSERT OR IGNORE INTO PostLinks (PostId, RelatedId) VALUES ($a, $b), ($b, $a);";
            cmd.Parameters.AddWithValue("$a", postId);
            cmd.Parameters.AddWithValue("$b", relatedId);
            cmd.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    /// <summary>One below the lowest id any post, bin tombstone or finished upload has used, so an id is never handed out twice (a purged post leaves a tombstone).</summary>
    private long NextId()
    {
        long lowest = 0;
        using (var device = new SqliteConnection($"Data Source={_paths.DeviceDatabasePath};Mode=ReadOnly"))
        {
            device.Open();
            lowest = Math.Min(lowest, Min(device, "SELECT MIN(Id) FROM Posts;"));
        }
        using var app = OpenApp();
        lowest = Math.Min(lowest, Min(app, "SELECT MIN(PostId) FROM DeletedPosts;"));
        lowest = Math.Min(lowest, Min(app, "SELECT MIN(PostId) FROM CustomUploads;"));
        return lowest - 1;
    }

    private static long Min(SqliteConnection connection, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar() is long value ? value : 0;
    }

    private static string Md5Of(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(MD5.HashData(stream));
    }

    /// <summary>Width and height of an image file from its header (no full decode); null for anything that is not an image.</summary>
    public static (int Width, int Height)? ImageSize(string path)
    {
        try
        {
            using var codec = SKCodec.Create(path);
            return codec is null ? null : (codec.Info.Width, codec.Info.Height);
        }
        catch (Exception) { return null; }
    }

    private static void MakePreview(string file, string ext, string previewPath)
    {
        if (ext is not ("jpg" or "png" or "gif" or "webp") || File.Exists(previewPath)) return;
        try { FlashPreview.WriteJpeg(file, previewPath); }
        catch (Exception) { /* no preview: the post is still saved */ }
    }

    private void Done(long id, long postId) => Execute("UPDATE CustomUploads SET PostId = $post, StagedPath = '' WHERE Id = $id;", id, ("$post", postId));
    private void Fail(long id, string error) => Execute("UPDATE CustomUploads SET Error = $error WHERE Id = $id;", id, ("$error", error));

    private void Execute(string sql, long id, (string Name, object Value) extra)
    {
        using var connection = OpenApp();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue(extra.Name, extra.Value);
        cmd.ExecuteNonQuery();
    }

    private SqliteConnection OpenApp()
    {
        var connection = new SqliteConnection($"Data Source={_paths.AppDatabasePath}");
        connection.Open();
        return connection;
    }
}
