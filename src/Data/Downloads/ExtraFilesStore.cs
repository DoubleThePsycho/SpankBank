using Microsoft.Data.Sqlite;

namespace SpankBank.Data.Downloads;

/// <summary>A file that belongs to a post besides the post's own: an alternative version the user added (for example an artist's paid
/// edit of an image the site has). Stored under the media root like every file (<c>ab/cd/md5.ext</c>).</summary>
public sealed record ExtraFile(string Md5, string Ext, int? Width, int? Height, long? FileSize, string? Source, string? Label, int Position = 0);

/// <summary>
/// The extra files of posts (app state, <c>ExtraFiles</c> and <c>PostExtraFiles</c>). A file is one row however many posts it belongs to,
/// so the same file can be attached to several posts without being stored twice. The post's own file (the catalog's md5) never appears
/// here. Detaching removes the link only: the file stays on disk, because it cannot be downloaded again.
/// </summary>
public sealed class ExtraFilesStore
{
    private readonly DatabasePaths _paths;

    public ExtraFilesStore(DatabasePaths paths) => _paths = paths;

    /// <summary>The extra files of a post, in the order they were attached.</summary>
    public IReadOnlyList<ExtraFile> GetForPost(long postId)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT f.Md5, f.Ext, f.Width, f.Height, f.FileSize, f.Source, f.Label, p.Position
            FROM PostExtraFiles p JOIN ExtraFiles f ON f.Md5 = p.Md5
            WHERE p.PostId = $post ORDER BY p.Position, f.AddedAt;
            """;
        cmd.Parameters.AddWithValue("$post", postId);
        return Read(cmd);
    }

    public ExtraFile? Get(string md5)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT Md5, Ext, Width, Height, FileSize, Source, Label, 0 FROM ExtraFiles WHERE Md5 = $md5;";
        cmd.Parameters.AddWithValue("$md5", md5);
        return Read(cmd).FirstOrDefault();
    }

    /// <summary>The posts a file is attached to.</summary>
    public IReadOnlyList<long> PostsOf(string md5)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT PostId FROM PostExtraFiles WHERE Md5 = $md5 ORDER BY PostId;";
        cmd.Parameters.AddWithValue("$md5", md5);
        using var reader = cmd.ExecuteReader();
        var ids = new List<long>();
        while (reader.Read()) ids.Add(reader.GetInt64(0));
        return ids;
    }

    /// <summary>Attaches the file to each post (the file's row is kept if there is one; a new source or label fills in what it lacks). Returns the posts it was not attached to before.</summary>
    public IReadOnlyList<long> Attach(ExtraFile file, IReadOnlyCollection<long> postIds)
    {
        var added = new List<long>();
        using var connection = Open();
        using var transaction = connection.BeginTransaction();

        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = transaction;
            cmd.CommandText = """
                INSERT INTO ExtraFiles (Md5, Ext, Width, Height, FileSize, Source, Label, AddedAt)
                VALUES ($md5, $ext, $width, $height, $size, $source, $label, $now)
                ON CONFLICT(Md5) DO UPDATE SET Source = COALESCE(Source, $source), Label = COALESCE(Label, $label);
                """;
            cmd.Parameters.AddWithValue("$md5", file.Md5);
            cmd.Parameters.AddWithValue("$ext", file.Ext);
            cmd.Parameters.AddWithValue("$width", (object?)file.Width ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$height", (object?)file.Height ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$size", (object?)file.FileSize ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$source", string.IsNullOrWhiteSpace(file.Source) ? DBNull.Value : file.Source.Trim());
            cmd.Parameters.AddWithValue("$label", string.IsNullOrWhiteSpace(file.Label) ? DBNull.Value : file.Label.Trim());
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("o"));
            cmd.ExecuteNonQuery();
        }

        foreach (var postId in postIds.Distinct())
        {
            using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = """
                INSERT OR IGNORE INTO PostExtraFiles (PostId, Md5, Position)
                VALUES ($post, $md5, (SELECT COALESCE(MAX(Position), 0) + 1 FROM PostExtraFiles WHERE PostId = $post));
                """;
            cmd.Parameters.AddWithValue("$post", postId);
            cmd.Parameters.AddWithValue("$md5", file.Md5);
            if (cmd.ExecuteNonQuery() > 0) added.Add(postId);
        }

        transaction.Commit();
        return added;
    }

    /// <summary>The extra file chosen as the post's main one, or null when the post's own file is (the default).</summary>
    public string? GetMain(long postId)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT m.Md5 FROM PostMainFile m JOIN PostExtraFiles p ON p.PostId = m.PostId AND p.Md5 = m.Md5
            WHERE m.PostId = $post;
            """;
        cmd.Parameters.AddWithValue("$post", postId);
        return cmd.ExecuteScalar() as string;
    }

    /// <summary>Makes an extra file of the post its main one; null (or a file that is not an extra file of the post) goes back to the post's own file.</summary>
    public void SetMain(long postId, string? md5)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = md5 is null
            ? "DELETE FROM PostMainFile WHERE PostId = $post;"
            : """
              DELETE FROM PostMainFile WHERE PostId = $post AND NOT EXISTS (SELECT 1 FROM PostExtraFiles WHERE PostId = $post AND Md5 = $md5);
              INSERT INTO PostMainFile (PostId, Md5) SELECT $post, $md5 WHERE EXISTS (SELECT 1 FROM PostExtraFiles WHERE PostId = $post AND Md5 = $md5)
              ON CONFLICT(PostId) DO UPDATE SET Md5 = excluded.Md5;
              """;
        cmd.Parameters.AddWithValue("$post", postId);
        if (md5 is not null) cmd.Parameters.AddWithValue("$md5", md5);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Takes the file off one post. The file itself stays on disk and in <c>ExtraFiles</c>.</summary>
    public bool Detach(long postId, string md5)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            DELETE FROM PostMainFile WHERE PostId = $post AND Md5 = $md5;
            DELETE FROM PostExtraFiles WHERE PostId = $post AND Md5 = $md5;
            """;
        cmd.Parameters.AddWithValue("$post", postId);
        cmd.Parameters.AddWithValue("$md5", md5);
        return cmd.ExecuteNonQuery() > 0;
    }

    private static List<ExtraFile> Read(SqliteCommand cmd)
    {
        using var reader = cmd.ExecuteReader();
        var files = new List<ExtraFile>();
        while (reader.Read())
            files.Add(new ExtraFile(reader.GetString(0), reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetInt32(2), reader.IsDBNull(3) ? null : reader.GetInt32(3),
                reader.IsDBNull(4) ? null : reader.GetInt64(4), reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6), reader.GetInt32(7)));
        return files;
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection($"Data Source={_paths.AppDatabasePath}");
        connection.Open();
        return connection;
    }
}
