using Microsoft.Data.Sqlite;

namespace SpankBank.Data;

/// <summary>
/// Empties a database's write-ahead log (the <c>-wal</c> file). A bulk import writes gigabytes; while any reader holds the database
/// open SQLite cannot reset the log, so it is left behind, and the next connection that opens the database after all others closed
/// has to scan all of it before anyone may read ("database is locked" for the others, minutes long). Running this once the import
/// is done keeps the log small.
/// </summary>
public static class WalCheckpoint
{
    /// <param name="Busy">Readers kept part of the log from being emptied (it is tried again at the next call).</param>
    /// <param name="BytesBefore">Size of the log file before, and after, the checkpoint.</param>
    public sealed record Result(bool Busy, long BytesBefore, long BytesAfter);

    /// <summary>Checkpoints and truncates the log; waits up to <paramref name="wait"/> for readers on an older view to finish.</summary>
    public static Result Truncate(string databasePath, TimeSpan? wait = null)
    {
        var walPath = databasePath + "-wal";
        long Size() => File.Exists(walPath) ? new FileInfo(walPath).Length : 0;
        var before = Size();

        using var connection = new SqliteConnection($"Data Source={databasePath};Pooling=False");
        connection.Open();
        using var timeout = connection.CreateCommand();
        timeout.CommandText = $"PRAGMA busy_timeout = {(int)(wait ?? TimeSpan.FromSeconds(30)).TotalMilliseconds};";
        timeout.ExecuteNonQuery();

        using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
        using var reader = cmd.ExecuteReader();
        var busy = reader.Read() && reader.GetInt32(0) != 0;
        reader.Close();
        connection.Close();
        return new Result(busy, before, Size());
    }
}
