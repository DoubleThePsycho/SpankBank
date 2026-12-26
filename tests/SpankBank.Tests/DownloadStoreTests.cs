using SpankBank.Core.Models;
using SpankBank.Data.Downloads;
using SpankBank.Data.Repositories;

namespace SpankBank.Tests;

public class DownloadStoreTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly TempDatabases _db = new();
    private readonly DownloadStore _store;

    public DownloadStoreTests()
    {
        _store = new DownloadStore(_db.Paths);
        var watches = new WatchesRepository(_db.Paths.AppDatabasePath, _db.Paths.ServerDatabasePath);
        var watch = watches.Add(WatchedItemType.Artist, "someone", "someone")!.Value;
        foreach (var id in new[] { 1, 2, 3 })
            _db.Execute(_db.Paths.AppDatabasePath, $"INSERT INTO WatchMatches (WatchedItemId, PostId) VALUES ({watch}, {id});");
    }

    public void Dispose() => _db.Dispose();

    private static CatalogPost Post(long id) => new(id, new string('a', 32), "png", false, 0, 0, 10, 10, 100,
        "2026-01-01", "2026-01-01", "tag", null, null, null);

    [Fact]
    public void Matched_posts_are_pending_until_saved()
    {
        Assert.Equal(3, _store.CountPending(Now));
        _store.MarkSaved(Post(1), LocalPostStatus.Downloaded);
        Assert.Equal(2, _store.CountPending(Now));
        Assert.DoesNotContain(1L, _store.NextPending(10, Now));
    }

    [Fact]
    public void Saving_a_post_again_keeps_what_the_sync_and_the_first_save_recorded()
    {
        _store.MarkSaved(Post(1), LocalPostStatus.Recovered, "Wayback Machine");
        _db.Execute(_db.Paths.DeviceDatabasePath, "UPDATE Posts SET ExpungedAt = '2026-12-01T00:00:00+00:00', Source = 'https://example.com/a' WHERE Id = 1;");
        var savedAt = _db.Text(_db.Paths.DeviceDatabasePath, "SELECT SavedAt FROM Posts WHERE Id = 1;");

        _store.MarkSaved(Post(1) with { TagString = "changed", Score = 5 }, LocalPostStatus.Downloaded);

        Assert.Equal("2026-12-01T00:00:00+00:00", _db.Text(_db.Paths.DeviceDatabasePath, "SELECT ExpungedAt FROM Posts WHERE Id = 1;"));
        Assert.Equal("https://example.com/a", _db.Text(_db.Paths.DeviceDatabasePath, "SELECT Source FROM Posts WHERE Id = 1;"));
        Assert.Equal(savedAt, _db.Text(_db.Paths.DeviceDatabasePath, "SELECT SavedAt FROM Posts WHERE Id = 1;"));
        Assert.Equal("Wayback Machine", _db.Text(_db.Paths.DeviceDatabasePath, "SELECT RestoredFrom FROM Posts WHERE Id = 1;"));
        Assert.Equal("changed", _db.Text(_db.Paths.DeviceDatabasePath, "SELECT TagString FROM Posts WHERE Id = 1;")); // the values themselves are updated
        Assert.Equal(1, _db.Scalar(_db.Paths.DeviceDatabasePath, "SELECT COUNT(*) FROM Posts;"));
    }

    [Fact]
    public void A_post_saved_again_after_a_bin_restore_gap_keeps_its_expunged_mark()
    {
        _store.MarkSaved(Post(1), LocalPostStatus.Downloaded);
        _db.Execute(_db.Paths.DeviceDatabasePath, "UPDATE Posts SET ExpungedAt = '2026-12-01T00:00:00+00:00', SavedAt = NULL WHERE Id = 1;"); // binned, not purged

        _store.MarkSaved(Post(1), LocalPostStatus.Downloaded);

        Assert.Equal("2026-12-01T00:00:00+00:00", _db.Text(_db.Paths.DeviceDatabasePath, "SELECT ExpungedAt FROM Posts WHERE Id = 1;"));
        Assert.NotEqual(0, _db.Scalar(_db.Paths.DeviceDatabasePath, "SELECT SavedAt IS NOT NULL FROM Posts WHERE Id = 1;"));
    }

    [Fact]
    public void Posts_the_export_marks_deleted_come_after_the_others_and_never_crowd_them_out()
    {
        foreach (var id in new[] { 1, 2 })
            _db.Execute(_db.Paths.ServerDatabasePath, $"INSERT INTO Posts (Id, CreatedAt, UpdatedAt, Md5, FileExt, IsDeleted) VALUES ({id}, '2026-01-01', '2026-01-01', '{new string('a', 32)}', 'png', 1);");

        // Room left over goes to the deleted ones, after the normal post.
        Assert.Equal([3L, 1L, 2L], _store.NextPending(10, Now).Take(1).Concat(_store.NextPending(10, Now).Skip(1).Order()).ToArray());

        // In a small batch the normal posts keep every place; deleted ones only get their few reserved places in big batches.
        Assert.Equal([3L], _store.NextPending(2, Now).Where(id => id == 3).ToArray());
        Assert.Equal(2, _store.NextPending(2, Now).Count);
    }

    [Fact]
    public void An_expunged_post_is_never_queued_but_keeps_its_catalog_row_and_its_mark()
    {
        foreach (var id in new[] { 1, 2, 3 })
            _db.Execute(_db.Paths.ServerDatabasePath, $"INSERT INTO Posts (Id, CreatedAt, UpdatedAt, Md5, FileExt, IsDeleted) VALUES ({id}, '2026-01-01', '2026-01-01', '{new string('a', 32)}', 'png', {(id == 2 ? 1 : 0)});");
        _db.Execute(_db.Paths.ServerDatabasePath, "INSERT INTO PostsNotInExport (Id) VALUES (1), (2);"); // the export stopped listing a live and a deleted post

        foreach (var skip in new[] { false, true })
        {
            Assert.Equal([3L], _store.NextPending(100, Now, skipInferiorDeleted: skip).ToArray());
            Assert.Equal(1, _store.CountPending(Now, skip));
        }
        Assert.Equal(3, _db.Scalar(_db.Paths.ServerDatabasePath, "SELECT COUNT(*) FROM Posts;"));
        Assert.Equal(2, _db.Scalar(_db.Paths.AppDatabasePath, "SELECT COUNT(*) FROM WatchMatches WHERE PostId IN (1, 2);")); // still matched
    }

    [Fact]
    public void Deletion_reasons_are_not_looked_up_for_posts_the_export_no_longer_lists()
    {
        MarkDeletedInExport(1, 2);
        _db.Execute(_db.Paths.ServerDatabasePath, "INSERT INTO PostsNotInExport (Id) VALUES (1);"); // deleted on the site, then expunged
        foreach (var id in new[] { 1, 2 })
            _store.MarkSaved(_store.GetCatalogPost(id)!, LocalPostStatus.Downloaded);
        _db.Execute(_db.Paths.AppDatabasePath, "DELETE FROM DeletionReasons;");

        Assert.Equal([2L], _store.LocalDeletedPostsNeedingReason(10).ToArray());

        _db.Execute(_db.Paths.DeviceDatabasePath, "UPDATE Posts SET SavedAt = NULL;"); // back to waiting in the queue
        Assert.Equal([2L], _store.PostsNeedingDeletionReason(10).ToArray());
    }

    [Fact]
    public void The_pending_count_is_what_the_queue_can_hand_out_whatever_the_setting()
    {
        // 1 normal, 2 deleted with no reason known yet, 3 deleted as an inferior version, 4 deleted for another reason, 5 expunged, 6 on this device, 7 waiting out a retry.
        _db.Execute(_db.Paths.ServerDatabasePath, string.Join(" ", Enumerable.Range(1, 7).Select(id =>
            $"INSERT OR REPLACE INTO Posts (Id, CreatedAt, UpdatedAt, Md5, FileExt, IsDeleted) VALUES ({id}, '2026-01-01', '2026-01-01', '{new string('a', 32)}', 'png', {(id is 2 or 3 or 4 ? 1 : 0)});")));
        var watch = _db.Scalar(_db.Paths.AppDatabasePath, "SELECT Id FROM WatchedItems LIMIT 1;");
        foreach (var id in new[] { 4, 5, 6, 7 })
            _db.Execute(_db.Paths.AppDatabasePath, $"INSERT INTO WatchMatches (WatchedItemId, PostId) VALUES ({watch}, {id});");
        _db.Execute(_db.Paths.ServerDatabasePath, "INSERT INTO PostsNotInExport (Id) VALUES (5);");
        _store.SaveDeletionReasons(new Dictionary<long, string?> { [3] = "Duplicate or inferior version of another post (post #9)", [4] = "Paysite, commercial, or subscription content", [5] = "Duplicate or inferior version of another post (post #9)" });
        _store.MarkSaved(_store.GetCatalogPost(6)!, LocalPostStatus.Downloaded);
        _db.Execute(_db.Paths.AppDatabasePath, $"INSERT INTO DownloadAttempts (PostId, Attempts, LastAttemptAt, NextAttemptAt, LastError) VALUES (7, 1, '2026-01-01', '2027-01-01', 'timed out');");

        Assert.Equal([1L, 2L, 3L, 4L], _store.NextPending(100, Now).Order().ToArray());
        Assert.Equal(4, _store.CountPending(Now));
        // The setting holds back 3 (inferior) and 2 (reason not looked up yet): they are not in the queue, so they are not in the count either.
        Assert.Equal([1L, 4L], _store.NextPending(100, Now, skipInferiorDeleted: true).Order().ToArray());
        Assert.Equal(2, _store.CountPending(Now, skipInferiorDeleted: true));
    }

    [Fact]
    public void A_post_saved_while_expunged_is_marked_at_once_keeps_an_earlier_mark_and_loses_it_when_listed_again()
    {
        foreach (var id in new[] { 1, 2 })
            _db.Execute(_db.Paths.ServerDatabasePath, $"INSERT INTO Posts (Id, CreatedAt, UpdatedAt, Md5, FileExt, IsDeleted) VALUES ({id}, '2026-01-01', '2026-01-01', '{new string('a', 32)}', 'png', 0);");
        _db.Execute(_db.Paths.ServerDatabasePath, "INSERT INTO PostsNotInExport (Id) VALUES (1);");
        string? Mark(int id) => _db.Text(_db.Paths.DeviceDatabasePath, $"SELECT ExpungedAt FROM Posts WHERE Id = {id};");

        Assert.True(_store.GetCatalogPost(1)!.Expunged);
        Assert.False(_store.GetCatalogPost(2)!.Expunged);

        _store.MarkSaved(_store.GetCatalogPost(1)!, LocalPostStatus.Recovered, "Wayback Machine");
        _store.MarkSaved(_store.GetCatalogPost(2)!, LocalPostStatus.Downloaded);
        var first = Mark(1);
        Assert.NotNull(first);                  // no waiting for the next sync
        Assert.Null(Mark(2));                   // an ordinary post is not marked

        _store.MarkSaved(_store.GetCatalogPost(1)!, LocalPostStatus.Downloaded); // saved again: the mark stays as it was
        Assert.Equal(first, Mark(1));

        _db.Execute(_db.Paths.ServerDatabasePath, "DELETE FROM PostsNotInExport;"); // a later export lists it again
        new LocalCatalogSync(_db.Paths).Run();
        Assert.Null(Mark(1));
    }

    private void MarkDeletedInExport(params int[] ids)
    {
        foreach (var id in ids)
            _db.Execute(_db.Paths.ServerDatabasePath, $"INSERT INTO Posts (Id, CreatedAt, UpdatedAt, Md5, FileExt, IsDeleted) VALUES ({id}, '2026-01-01', '2026-01-01', '{new string('a', 32)}', 'png', 1);");
    }

    [Fact]
    public void The_skip_setting_holds_back_deleted_posts_until_their_reason_is_known_and_drops_inferior_ones()
    {
        MarkDeletedInExport(1, 2);

        // Off: deleted posts are tried like before, whatever the reason.
        Assert.Equal([1L, 2L, 3L], _store.NextPending(10, Now).Order().ToArray());
        Assert.Equal([1L, 2L], _store.PostsNeedingDeletionReason(10).Order().ToArray());

        // On, reasons unknown: only the normal post goes ahead.
        Assert.Equal([3L], _store.NextPending(10, Now, skipInferiorDeleted: true));

        var recognised = _store.SaveDeletionReasons(new Dictionary<long, string?> { [1] = "Duplicate or inferior version of another post (post #9)", [2] = "Paysite, commercial, or subscription content" });

        Assert.Equal(1, recognised);
        Assert.Empty(_store.PostsNeedingDeletionReason(10));
        Assert.Equal([2L, 3L], _store.NextPending(10, Now, skipInferiorDeleted: true).Order().ToArray());
        Assert.Equal(2, _store.CountPending(Now, skipInferiorDeleted: true));
        Assert.Equal((1, 0), _store.CountRecognisedDeletions());

        // Off again: the skipped post is eligible again.
        Assert.Equal([1L, 2L, 3L], _store.NextPending(10, Now).Order().ToArray());
        Assert.Equal(3, _store.CountPending(Now));
    }

    [Fact]
    public void Where_a_deleted_post_was_restored_from_is_remembered_and_kept_when_it_is_saved_again()
    {
        _store.MarkSaved(Post(1), LocalPostStatus.Recovered, "Wayback Machine");
        _store.MarkSaved(Post(1), LocalPostStatus.Recovered); // saved again without a source: the earlier one stays

        Assert.Equal("Wayback Machine", new DownloadedPostsRepository(_db.Paths.DeviceDatabasePath).GetPost(1)!.RestoredFrom);
        Assert.Null(new DownloadedPostsRepository(_db.Paths.DeviceDatabasePath).GetPost(2));
    }

    [Fact]
    public void Posts_on_the_device_that_are_deleted_on_the_site_get_their_reason_looked_up_once()
    {
        MarkDeletedInExport(1, 2);
        _store.MarkSaved(Post(1), LocalPostStatus.Downloaded);
        _store.MarkSaved(Post(2), LocalPostStatus.Downloaded);

        Assert.Equal([1L, 2L], _store.LocalDeletedPostsNeedingReason(10).Order().ToArray());

        _store.SaveDeletionReasons(new Dictionary<long, string?> { [1] = "Paysite/commercial content", [2] = null });

        Assert.Empty(_store.LocalDeletedPostsNeedingReason(10));
        Assert.Equal("Paysite/commercial content", _store.GetDeletionReason(1));
        Assert.Null(_store.GetDeletionReason(2));
    }

    [Fact]
    public void Reasons_that_came_back_empty_can_be_forgotten_so_the_posts_are_looked_up_again()
    {
        MarkDeletedInExport(1, 2);
        _store.MarkSaved(Post(1), LocalPostStatus.Downloaded);
        _store.MarkSaved(Post(2), LocalPostStatus.Downloaded);
        _store.SaveDeletionReasons(new Dictionary<long, string?> { [1] = "Paysite/commercial content", [2] = null });

        Assert.Equal(1, _store.ForgetUnknownDeletionReasons());

        Assert.Equal([2L], _store.LocalDeletedPostsNeedingReason(10).ToArray());
        Assert.Equal("Paysite/commercial content", _store.GetDeletionReason(1));
    }

    [Fact]
    public void A_deleted_post_without_any_reason_is_still_recovered_and_low_effort_edits_are_skipped()
    {
        MarkDeletedInExport(1, 2);
        _store.SaveDeletionReasons(new Dictionary<long, string?> { [1] = null, [2] = "Does not meet minimum quality standards (Trivial or low quality edit)" });

        Assert.Equal([1L, 3L], _store.NextPending(10, Now, skipInferiorDeleted: true).Order().ToArray());
        Assert.Equal((0, 1), _store.CountRecognisedDeletions());
    }

    [Fact]
    public void Lost_posts_with_a_source_to_try_are_queued_again_but_others_stay_lost()
    {
        foreach (var (id, source) in new[] { (1, "https://inkbunny.net/s/5"), (2, "https://www.furaffinity.net/view/9/"), (3, "https://inkbunny.net/files/full/1/1.png") })
            _db.Execute(_db.Paths.ServerDatabasePath, $"INSERT INTO Posts (Id, CreatedAt, UpdatedAt, Md5, FileExt, IsDeleted, Source) VALUES ({id}, '2026-01-01', '2026-01-01', '{new string('a', 32)}', 'png', 1, '{source}');");
        foreach (var id in new[] { 1, 2, 3 }) _store.RecordFailure(id, "Deleted on e6ai and not found at its sources or in the Wayback Machine.", TimeSpan.FromDays(30));

        Assert.Equal(2, _store.RetryLostWithSources(DateTimeOffset.UtcNow));

        var next = _store.NextPending(10, DateTimeOffset.UtcNow.AddSeconds(1));
        Assert.Contains(1L, next);
        Assert.Contains(3L, next);
        Assert.DoesNotContain(2L, next);
    }

    [Fact]
    public void A_lost_verdict_on_a_post_the_export_calls_live_is_forgotten_and_lost_posts_stay_out_of_the_problem_list()
    {
        MarkDeletedInExport(1);
        _db.Execute(_db.Paths.ServerDatabasePath, $"INSERT INTO Posts (Id, CreatedAt, UpdatedAt, Md5, FileExt, IsDeleted) VALUES (2, '2026-01-01', '2026-01-01', '{new string('b', 32)}', 'png', 0);");
        _store.RecordFailure(1, "Deleted on e6ai and not found at its sources or in the Wayback Machine.", TimeSpan.FromDays(30));
        _store.RecordFailure(2, "Deleted on e6ai and not found at its sources or in the Wayback Machine.", TimeSpan.FromDays(30));
        _store.RecordFailure(3, "Newer than the last export; waiting for the next one.", TimeSpan.FromDays(1));

        Assert.Equal(1, _store.ForgetLostThatAreLive()); // post 2: lost on record, live in the export

        Assert.Equal(1, _store.CountProblems()); // post 3 only: post 1 is lost, post 2 was forgotten
        Assert.Equal([3L], _store.GetProblems(10).Select(p => p.PostId).ToArray());
        Assert.Equal(1, _store.CountLost());
    }

    [Fact]
    public void Deleted_posts_are_left_out_while_the_archive_is_off_limits()
    {
        foreach (var id in new[] { 1, 2 })
            _db.Execute(_db.Paths.ServerDatabasePath, $"INSERT INTO Posts (Id, CreatedAt, UpdatedAt, Md5, FileExt, IsDeleted) VALUES ({id}, '2026-01-01', '2026-01-01', '{new string('a', 32)}', 'png', 1);");

        Assert.Equal([3L], _store.NextPending(10, Now, includeDeleted: false));
        Assert.Equal(3, _store.NextPending(10, Now).Count);
    }

    [Fact]
    public void A_post_waiting_out_a_retry_is_neither_next_nor_counted()
    {
        _store.RecordFailure(2, "boom", TimeSpan.FromHours(1));

        Assert.DoesNotContain(2L, _store.NextPending(10, DateTimeOffset.UtcNow));
        Assert.Equal(2, _store.CountPending(DateTimeOffset.UtcNow));
    }

    [Fact]
    public void A_post_comes_back_once_its_retry_time_has_passed()
    {
        _store.RecordFailure(2, "boom", TimeSpan.FromHours(1));
        var later = DateTimeOffset.UtcNow.AddHours(2);

        Assert.Contains(2L, _store.NextPending(10, later));
        Assert.Equal(3, _store.CountPending(later));
    }

    [Fact]
    public void Saving_clears_retry_bookkeeping_and_counts_today()
    {
        _store.RecordFailure(1, "boom", TimeSpan.FromHours(1));
        _store.MarkSaved(Post(1), LocalPostStatus.Downloaded);

        Assert.Empty(_store.GetProblems(10));
        Assert.Equal(1, _store.SavedToday());
    }

    [Fact]
    public void Saving_twice_is_idempotent()
    {
        _store.MarkSaved(Post(1), LocalPostStatus.Downloaded);
        _store.MarkSaved(Post(1), LocalPostStatus.Downloaded);

        Assert.Equal(1, _db.Scalar(_db.Paths.DeviceDatabasePath, "SELECT COUNT(*) FROM Posts WHERE Id = 1;"));
        Assert.Equal(1, _store.SavedToday());
    }

    [Fact]
    public void A_crash_after_the_device_write_still_counts_the_post_and_is_not_retried()
    {
        // The device row is written, the app-database step never ran: no log row, retry row still there.
        _store.RecordFailure(1, "boom", TimeSpan.FromMinutes(-5));
        _db.Execute(_db.Paths.DeviceDatabasePath, $"""
            INSERT INTO Posts (Id, CreatedAt, UpdatedAt, Md5, SavedAt, Status)
            VALUES (1, '2026-01-01', '2026-01-01', '{new string('a', 32)}', '{DateTimeOffset.UtcNow:o}', 1);
            """);

        Assert.Equal(1, _store.SavedToday());
        Assert.DoesNotContain(1L, _store.NextPending(10, DateTimeOffset.UtcNow));
        Assert.Equal(2, _store.CountPending(DateTimeOffset.UtcNow));

        _store.MarkSaved(Post(1), LocalPostStatus.Downloaded); // the redo after restart
        Assert.Equal(1, _store.SavedToday());
        Assert.Empty(_store.GetProblems(10));
    }

    [Fact]
    public void A_crash_before_the_device_write_leaves_the_post_pending_and_uncounted()
    {
        Assert.Equal(0, _store.SavedToday());
        Assert.Contains(1L, _store.NextPending(10, Now));
    }

    [Fact]
    public void Saving_again_keeps_the_original_SavedAt()
    {
        _db.Execute(_db.Paths.DeviceDatabasePath, $"""
            INSERT INTO Posts (Id, CreatedAt, UpdatedAt, Md5, SavedAt, Status)
            VALUES (1, '2026-01-01', '2026-01-01', '{new string('a', 32)}', '2020-05-05T00:00:00.0000000+00:00', 1);
            """);

        _store.MarkSaved(Post(1), LocalPostStatus.Downloaded);

        Assert.Equal(1, _db.Scalar(_db.Paths.DeviceDatabasePath,
            "SELECT COUNT(*) FROM Posts WHERE Id = 1 AND SavedAt = '2020-05-05T00:00:00.0000000+00:00';"));
        Assert.Equal(0, _store.SavedToday());
    }
}
