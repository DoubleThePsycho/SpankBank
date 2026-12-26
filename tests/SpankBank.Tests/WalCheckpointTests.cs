using Microsoft.Data.Sqlite;
using SpankBank.Data;

namespace SpankBank.Tests;

public class WalCheckpointTests : IDisposable
{
    private readonly TempDatabases _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public void A_log_left_by_a_bulk_write_is_emptied()
    {
        var path = _db.Paths.ServerDatabasePath;
        // A reader on an older view keeps SQLite from resetting the log while the rows are written, as the web does during an import.
        using var reader = new SqliteConnection($"Data Source={path};Pooling=False");
        reader.Open();
        using (var begin = reader.CreateCommand()) { begin.CommandText = "BEGIN; SELECT COUNT(*) FROM Tags;"; begin.ExecuteScalar(); }

        _db.Execute(path, "CREATE TABLE Filler (Id INTEGER PRIMARY KEY, Text TEXT);");
        using (var writer = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            writer.Open();
            using var tx = writer.BeginTransaction();
            using var cmd = writer.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO Filler (Text) VALUES (hex(randomblob(2000)));";
            for (var i = 0; i < 2000; i++) cmd.ExecuteNonQuery();
            tx.Commit();
        }
        Assert.True(new FileInfo(path + "-wal").Length > 1_000_000);

        using (var end = reader.CreateCommand()) { end.CommandText = "COMMIT;"; end.ExecuteNonQuery(); }
        var result = WalCheckpoint.Truncate(path, TimeSpan.FromSeconds(5));

        Assert.False(result.Busy);
        Assert.True(result.BytesBefore > 1_000_000);
        Assert.Equal(0, result.BytesAfter);
        Assert.Equal(2000, _db.Scalar(path, "SELECT COUNT(*) FROM Filler;"));
    }

    [Fact]
    public async Task A_log_file_that_disappears_while_it_is_measured_counts_as_empty()
    {
        // SQLite removes the log when the last connection closes; the size must never throw because that happened a moment ago.
        // (This was an intermittent failure of the next test: another test closing its pooled connection deleted the log between the
        // existence check and the size.)
        var folder = Path.Combine(Path.GetTempPath(), "spankbank-wal-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "db.sqlite-wal");
        Assert.Equal(0, WalCheckpoint.FileSize(path));
        using var stop = new CancellationTokenSource();
        var flipper = Task.Run(() => { while (!stop.IsCancellationRequested) { File.WriteAllBytes(path, [1, 2, 3]); File.Delete(path); } });
        try
        {
            for (var i = 0; i < 50_000; i++)
                Assert.Contains(WalCheckpoint.FileSize(path), new long[] { 0, 3 });
        }
        finally
        {
            stop.Cancel();
            await flipper;
            Directory.Delete(folder, recursive: true);
        }
        Assert.Equal(0, WalCheckpoint.FileSize(Path.Combine(folder, "gone", "db.sqlite-wal"))); // not even the folder
    }

    [Fact]
    public void Nothing_to_empty_is_not_an_error()
    {
        var result = WalCheckpoint.Truncate(_db.Paths.ServerDatabasePath, TimeSpan.FromSeconds(1));
        Assert.False(result.Busy);
        Assert.Equal(0, result.BytesAfter);
    }
}
