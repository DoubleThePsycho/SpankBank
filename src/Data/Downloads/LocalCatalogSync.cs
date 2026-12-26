using Microsoft.Data.Sqlite;
using SpankBank.Data.Import;
using SpankBank.Data.Repositories;

namespace SpankBank.Data.Downloads;

/// <summary>How many local posts <see cref="LocalCatalogSync"/> changed.</summary>
/// <param name="Expunged">Posts newly found missing from the site's export (their catalog rows are kept) (see <see cref="LocalCatalogSync.MaxNewExpunged"/>).</param>
/// <param name="ExpungedSkipped">So many posts looked missing at once that none were marked: more likely a broken catalog than expunged posts.</param>
public sealed record LocalSyncResult(int Tags, int Counters, int Expunged = 0, int ExpungedSkipped = 0);

/// <summary>
/// Keeps what searching needs from the catalog (server.sqlite, about 8 GB) copied onto the posts on this device (device.sqlite):
/// the tags, the favorite count and the deleted flag. Searching and the local tag counts read only that local copy, so they never have
/// to look every post up in the catalog (random reads that take many seconds when the catalog is not in the OS cache). e621 changes
/// these over time (implications, renamed artist tags, favorites, deletions), so after each export import and at worker start the posts
/// whose catalog values differ are updated.
/// </summary>
public sealed class LocalCatalogSync
{
    private readonly DatabasePaths _paths;

    /// <summary>
    /// More new "missing" posts than this in one run are held back, not marked: the site expunges a handful at a time, and a large number is more
    /// likely an export that was cut short (the import's own size check only catches a drop of more than 10 %). Nothing is lost by waiting: the
    /// next complete export empties the list again, and for a real mass removal <see cref="Import.ImportSettingsKeys.AcceptNextExpunged"/> lets
    /// the next sync mark them. The number held back is kept in <see cref="WorkerSettingsKeys.ExpungedHeldBack"/> for the Status page.
    /// </summary>
    public const int MaxNewExpunged = 1000;

    public LocalCatalogSync(DatabasePaths paths) => _paths = paths;

    public LocalSyncResult Run()
    {
        var settings = new SettingsRepository(_paths.AppDatabasePath);
        bool accepted = false;
        int tags, counters, expunged = 0, skipped = 0;
        using (var connection = new SqliteConnection($"Data Source={_paths.DeviceDatabasePath};Pooling=False"))
        {
            connection.Open();
            using (var attach = connection.CreateCommand())
            {
                attach.CommandText = $"ATTACH DATABASE '{_paths.ServerDatabasePath.Replace("'", "''")}' AS srv;";
                attach.ExecuteNonQuery();
            }
            tags = Update(connection, """
                UPDATE Posts SET TagString = s.TagString
                FROM srv.Posts AS s
                WHERE s.Id = Posts.Id AND s.TagString IS NOT NULL AND Posts.TagString IS NOT s.TagString;
                """);
            counters = Update(connection, """
                UPDATE Posts SET FavCount = s.FavCount, IsDeleted = s.IsDeleted
                FROM srv.Posts AS s
                WHERE s.Id = Posts.Id AND (Posts.FavCount IS NOT s.FavCount OR Posts.IsDeleted IS NOT s.IsDeleted);
                """);

            // The posts import keeps the catalog row of every saved post the site's export no longer lists (the site's staff expunged it) and
            // lists their ids in PostsNotInExport: those are the expunged posts. A post that is listed again loses the mark. A marked post
            // with no catalog row at all (a row an older import dropped) is left alone until the next import rebuilds it.
            if (Scalar(connection, "SELECT COUNT(*) FROM srv.sqlite_master WHERE type = 'table' AND name = 'PostsNotInExport';") != 0)
            {
                Update(connection, """
                    UPDATE Posts SET ExpungedAt = NULL
                    WHERE ExpungedAt IS NOT NULL AND EXISTS (SELECT 1 FROM srv.Posts s WHERE s.Id = Posts.Id)
                      AND NOT EXISTS (SELECT 1 FROM srv.PostsNotInExport k WHERE k.Id = Posts.Id);
                    """);
                const string missing = "SavedAt IS NOT NULL AND Id > 0 AND ExpungedAt IS NULL AND EXISTS (SELECT 1 FROM srv.PostsNotInExport k WHERE k.Id = Posts.Id)";
                var found = (int)Scalar(connection, $"SELECT COUNT(*) FROM Posts WHERE {missing};");
                accepted = settings.Get(ImportSettingsKeys.AcceptNextExpunged) == "true";
                if (found > MaxNewExpunged && !accepted) skipped = found;
                else if (found > 0)
                {
                    using var mark = connection.CreateCommand();
                    mark.CommandTimeout = 600;
                    mark.CommandText = $"UPDATE Posts SET ExpungedAt = $now WHERE {missing};";
                    mark.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("o"));
                    expunged = mark.ExecuteNonQuery();
                }
            }
        }

        if (accepted) settings.Set(ImportSettingsKeys.AcceptNextExpunged, "false"); // one run only, like the import's size check
        if (settings.Get(WorkerSettingsKeys.ExpungedHeldBack) != skipped.ToString())
            settings.Set(WorkerSettingsKeys.ExpungedHeldBack, skipped.ToString());

        // The web process rebuilds its local tag counts when this changes.
        if (tags > 0)
            settings.Set(WorkerSettingsKeys.LocalTagsSyncedAt, DateTimeOffset.UtcNow.ToString("o"));
        return new LocalSyncResult(tags, counters, expunged, skipped);
    }

    private static long Scalar(SqliteConnection connection, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandTimeout = 600;
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static int Update(SqliteConnection connection, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandTimeout = 600;
        cmd.CommandText = sql;
        return cmd.ExecuteNonQuery();
    }
}
