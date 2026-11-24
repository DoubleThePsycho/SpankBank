using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using SkiaSharp;
using SpankBank.Data.Downloads;
using SpankBank.Data.Repositories;
using SpankBank.Data.RubbishBin;

namespace SpankBank.Tests;

public class CustomPostTests : IDisposable
{
    private readonly TempDatabases _db = new();
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "spankbank-custom-" + Guid.NewGuid().ToString("N"));
    private readonly string _media;
    private readonly CustomPostStore _store;

    public CustomPostTests()
    {
        _media = Path.Combine(_folder, "media");
        Directory.CreateDirectory(_media);
        _store = new CustomPostStore(_db.Paths, new DownloadStore(_db.Paths));
    }

    public void Dispose()
    {
        _db.Dispose();
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { }
    }

    private static string Md5(byte[] data) => Convert.ToHexStringLower(MD5.HashData(data));

    private static byte[] Png(int width, int height, byte shade)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(new SKColor(shade, shade, shade));
        using var image = SKImage.FromBitmap(bitmap);
        return image.Encode(SKEncodedImageFormat.Png, 100).ToArray();
    }

    /// <summary>Stages a file the way the web app does and queues it; returns the queue id.</summary>
    private long Queue(byte[] data, string tags = "solo", int rating = 0, string? source = null, long? parent = null, string ext = "png", long[]? related = null)
    {
        var path = Path.Combine(_folder, Guid.NewGuid().ToString("N") + "." + ext);
        File.WriteAllBytes(path, data);
        return _store.Queue(path, ext, data.Length, null, rating, tags, source, parent, related);
    }

    private (long? PostId, string? Error) Result(long queueId)
    {
        var row = _store.Get([queueId]).Single();
        return (row.PostId, row.Error);
    }

    [Fact]
    public void A_file_becomes_a_custom_post_with_a_negative_id_and_its_file_in_the_md5_layout()
    {
        var data = Png(4, 3, 10);
        var id = Queue(data, tags: "solo canine", rating: 1, source: "https://example.org/post/1");

        Assert.Equal(1, _store.Process(_media));

        var (postId, error) = Result(id);
        Assert.Null(error);
        Assert.Equal(-1, postId);
        var md5 = Md5(data);
        Assert.True(File.Exists(MediaPaths.Original(_media, md5, "png")));
        Assert.True(File.Exists(MediaPaths.Preview(_media, md5)));

        var post = new DownloadedPostsRepository(_db.Paths.DeviceDatabasePath).GetPost(-1)!;
        Assert.Equal(md5, post.Md5);
        Assert.Equal("canine solo", post.TagString);
        Assert.Equal(SpankBank.Core.Models.LocalPostStatus.Custom, post.Status);
        Assert.Equal(SpankBank.Core.Models.PostRating.Questionable, post.Rating);
        Assert.Equal((4, 3), (post.Width, post.Height));
        Assert.Equal("https://example.org/post/1", post.Source);
        Assert.True(post.IsCustom);
    }

    [Fact]
    public void Each_new_post_takes_the_next_lower_id()
    {
        var first = Queue(Png(2, 2, 1));
        var second = Queue(Png(2, 2, 2));
        Assert.Equal(2, _store.Process(_media));
        Assert.Equal(-1, Result(first).PostId);
        Assert.Equal(-2, Result(second).PostId);
    }

    [Fact]
    public void An_id_a_bin_tombstone_still_holds_is_not_handed_out_again()
    {
        _db.Execute(_db.Paths.AppDatabasePath, "INSERT INTO DeletedPosts (PostId, DeletedAt, State, Reason) VALUES (-1, '2026-01-01', 2, 'user');");
        var id = Queue(Png(2, 2, 3));
        _store.Process(_media);
        Assert.Equal(-2, Result(id).PostId);
    }

    [Fact]
    public void The_parent_is_kept_so_the_original_lists_the_new_post_as_its_child()
    {
        _db.Execute(_db.Paths.DeviceDatabasePath, "INSERT INTO Posts (Id, CreatedAt, UpdatedAt, Md5, FileExt, SavedAt, Status) VALUES (7, '2024-01-01', '2024-01-01', 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa', 'png', '2026-01-01T00:00:00+00:00', 1);");
        Queue(Png(8, 8, 4), parent: 7);
        _store.Process(_media);

        var repository = new DownloadedPostsRepository(_db.Paths.DeviceDatabasePath);
        Assert.Equal(7, repository.GetPost(-1)!.ParentId);
        Assert.Equal([-1L], repository.GetChildIds(7));
    }

    [Fact]
    public void A_file_the_device_already_has_is_refused_and_names_the_post()
    {
        var data = Png(3, 3, 5);
        _db.Execute(_db.Paths.DeviceDatabasePath, $"INSERT INTO Posts (Id, CreatedAt, UpdatedAt, Md5, FileExt, SavedAt, Status) VALUES (9, '2024-01-01', '2024-01-01', '{Md5(data)}', 'png', '2026-01-01T00:00:00+00:00', 1);");
        var id = Queue(data);

        Assert.Equal(0, _store.Process(_media));
        var (postId, error) = Result(id);
        Assert.Null(postId);
        Assert.Contains("post #9", error);
        Assert.Contains("this device", error);
    }

    [Fact]
    public void A_file_the_catalog_has_is_refused_too()
    {
        var data = Png(3, 3, 6);
        _db.Execute(_db.Paths.ServerDatabasePath, $"INSERT INTO Posts (Id, CreatedAt, UpdatedAt, Md5, FileExt, IsDeleted) VALUES (12, '2024-01-01', '2024-01-01', '{Md5(data)}', 'png', 0);");
        var id = Queue(data);

        Assert.Equal(0, _store.Process(_media));
        Assert.Contains("post #12", Result(id).Error);
        Assert.False(_store.FindDuplicate(Md5(data))!.IsLocal);
    }

    [Fact]
    public void The_same_file_twice_in_one_batch_is_added_once()
    {
        var data = Png(3, 3, 7);
        var first = Queue(data);
        var second = Queue(data);
        Assert.Equal(1, _store.Process(_media));
        Assert.Equal(-1, Result(first).PostId);
        Assert.NotNull(Result(second).Error);
    }

    [Fact]
    public void Tags_are_lower_case_unique_and_sorted()
        => Assert.Equal("a b c", CustomPostStore.NormalizeTags("  C b\nA b  "));

    [Fact]
    public void The_parent_lookup_prefers_the_device_copy_and_falls_back_to_the_catalog()
    {
        _db.Execute(_db.Paths.ServerDatabasePath, "INSERT INTO Posts (Id, CreatedAt, UpdatedAt, Md5, FileExt, IsDeleted, Rating, TagString, Source, ImageWidth, ImageHeight) VALUES (20, '2024-01-01', '2024-01-01', 'bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb', 'jpg', 0, 2, 'solo canine', 'https://example.org/a', 100, 200);");

        var online = _store.GetParent(20)!;
        Assert.False(online.IsLocal);
        Assert.Equal("solo canine", online.Tags);
        Assert.Equal(2, online.Rating);
        Assert.Equal((100, 200), (online.Width, online.Height));

        _db.Execute(_db.Paths.DeviceDatabasePath, "INSERT INTO Posts (Id, CreatedAt, UpdatedAt, Md5, FileExt, SavedAt, Status, Rating, TagString) VALUES (20, '2024-01-01', '2024-01-01', 'bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb', 'jpg', '2026-01-01T00:00:00+00:00', 1, 1, 'local tags');");
        var local = _store.GetParent(20)!;
        Assert.True(local.IsLocal);
        Assert.Equal("local tags", local.Tags);
        Assert.Equal("https://example.org/a", local.Source); // the site's posts keep their sources in the catalog

        Assert.Null(_store.GetParent(999));
    }

    [Fact]
    public void Custom_posts_are_never_strays_and_come_first_in_the_default_order()
    {
        // Post 1 is on the device and matched by nothing (a stray); the custom post is too, but it is the user's own.
        _db.Execute(_db.Paths.DeviceDatabasePath, "INSERT INTO Posts (Id, CreatedAt, UpdatedAt, Md5, FileExt, SavedAt, Status) VALUES (1, '2024-01-01', '2024-01-01', 'cccccccccccccccccccccccccccccccc', 'png', '2026-01-01T00:00:00+00:00', 1);");
        Queue(Png(2, 2, 8));
        Queue(Png(2, 2, 9));
        _store.Process(_media);

        var search = new DownloadedPostSearch(_db.Paths);
        Assert.Equal([1L], search.Search("stray:true", 1, 50).Items.Select(i => i.Id).ToArray());
        Assert.Equal([-1L, -2L], search.Search("stray:false", 1, 50).Items.Select(i => i.Id).Order().ToArray().Reverse().ToArray());
        Assert.Equal(1, new StrayPosts(_db.Paths, new BinStore(_db.Paths)).Count());

        // Newest first: the last custom post added (-2), then -1, then the posts of the site.
        Assert.Equal([-2L, -1L, 1L], search.Search("", 1, 50).Items.Select(i => i.Id).ToArray());
    }

    [Fact]
    public void Finished_rows_and_forgotten_staged_files_are_cleaned_up_after_a_day()
    {
        var id = Queue(Png(2, 2, 11));
        _store.Process(_media);
        _db.Execute(_db.Paths.AppDatabasePath, $"UPDATE CustomUploads SET AddedAt = '2020-01-01T00:00:00+00:00' WHERE Id = {id};");

        _store.CleanUp();

        Assert.Empty(_store.Get([id]));
    }

    [Fact]
    public void A_post_can_be_related_to_several_posts_and_every_one_of_them_lists_it()
    {
        // 123 is on this device, 456 is only in the catalog: both are linked, and the links work from either side.
        _db.Execute(_db.Paths.DeviceDatabasePath, "INSERT INTO Posts (Id, CreatedAt, UpdatedAt, Md5, FileExt, SavedAt, Status) VALUES (123, '2024-01-01', '2024-01-01', 'dddddddddddddddddddddddddddddddd', 'png', '2026-01-01T00:00:00+00:00', 1);");
        Queue(Png(5, 5, 20), related: [123, 456]);
        Queue(Png(5, 5, 21), related: [123, 456, 123]);
        _store.Process(_media);

        var repository = new DownloadedPostsRepository(_db.Paths.DeviceDatabasePath);
        Assert.Equal([123L, 456L], repository.GetRelatedIds(-1));
        Assert.Equal([123L, 456L], repository.GetRelatedIds(-2));
        Assert.Equal([-2L, -1L], repository.GetRelatedIds(123));
        Assert.Equal([-2L, -1L], repository.GetRelatedIds(456));
        Assert.Null(repository.GetPost(-1)!.ParentId); // related is not parent and child
        Assert.Empty(repository.GetChildIds(123));
    }

    [Fact]
    public void Queued_links_are_removed_with_their_finished_upload()
    {
        var id = Queue(Png(5, 5, 22), related: [7]);
        _store.Process(_media);
        _db.Execute(_db.Paths.AppDatabasePath, $"UPDATE CustomUploads SET AddedAt = '2020-01-01T00:00:00+00:00' WHERE Id = {id};");

        _store.CleanUp();

        Assert.Equal(0, _db.Scalar(_db.Paths.AppDatabasePath, "SELECT COUNT(*) FROM CustomUploadLinks;"));
        Assert.Equal([7L], new DownloadedPostsRepository(_db.Paths.DeviceDatabasePath).GetRelatedIds(-1)); // the links themselves stay
    }

    // ---------------------------------------------------------------- extra files (attach)

    private void LocalPost(long id, string md5 = null!)
        => _db.Execute(_db.Paths.DeviceDatabasePath, $"INSERT INTO Posts (Id, CreatedAt, UpdatedAt, Md5, FileExt, SavedAt, Status) VALUES ({id}, '2024-01-01', '2024-01-01', '{md5 ?? new string((char)('a' + id % 20), 32)}', 'png', '2026-01-01T00:00:00+00:00', 1);");

    private long QueueAttach(byte[] data, long[] posts, string? source = null, string? label = null, string ext = "png")
    {
        var path = Path.Combine(_folder, Guid.NewGuid().ToString("N") + "." + ext);
        File.WriteAllBytes(path, data);
        return _store.QueueAttach(path, ext, data.Length, source, label, posts);
    }

    [Fact]
    public void An_attached_file_belongs_to_each_named_post_and_makes_no_post_of_its_own()
    {
        LocalPost(123);
        LocalPost(456);
        var data = Png(6, 4, 30);
        var id = QueueAttach(data, [123, 456], source: "https://example.org/paid/1", label: "paid");

        Assert.Equal(1, _store.Process(_media));

        var extras = new ExtraFilesStore(_db.Paths);
        var md5 = Md5(data);
        Assert.Equal([123L, 456L], extras.PostsOf(md5));
        var file = Assert.Single(extras.GetForPost(123));
        Assert.Equal((md5, "png", 6, 4, "paid", "https://example.org/paid/1"), (file.Md5, file.Ext, file.Width, file.Height, file.Label, file.Source));
        Assert.True(File.Exists(MediaPaths.Original(_media, md5, "png")));
        Assert.Equal(123, _store.Get([id]).Single().PostId);
        Assert.Equal(2, _db.Scalar(_db.Paths.DeviceDatabasePath, "SELECT COUNT(*) FROM Posts;")); // no new post
        Assert.Equal(1, _db.Scalar(_db.Paths.AppDatabasePath, "SELECT COUNT(*) FROM ExtraFiles;"));
    }

    [Fact]
    public void The_same_file_can_be_attached_to_more_posts_later_without_being_stored_twice()
    {
        LocalPost(123);
        LocalPost(456);
        var data = Png(6, 4, 31);
        QueueAttach(data, [123]);
        _store.Process(_media);
        var again = QueueAttach(data, [456]);

        Assert.Equal(1, _store.Process(_media));

        Assert.Null(Result(again).Error);
        Assert.Equal([123L, 456L], new ExtraFilesStore(_db.Paths).PostsOf(Md5(data)));
        Assert.Equal(1, _db.Scalar(_db.Paths.AppDatabasePath, "SELECT COUNT(*) FROM ExtraFiles;"));
    }

    [Fact]
    public void Only_posts_that_are_on_this_device_receive_a_file()
    {
        var id = QueueAttach(Png(3, 3, 32), [999]);
        Assert.Equal(0, _store.Process(_media));
        Assert.Contains("on this device", Result(id).Error);
        Assert.Equal(0, _db.Scalar(_db.Paths.AppDatabasePath, "SELECT COUNT(*) FROM ExtraFiles;"));
    }

    [Fact]
    public void A_posts_own_file_cannot_be_attached_and_an_extra_file_cannot_become_a_post()
    {
        var own = Png(3, 3, 33);
        LocalPost(5, Md5(own));
        var attachOwn = QueueAttach(own, [5]);
        _store.Process(_media);
        Assert.Contains("post #5", Result(attachOwn).Error);

        var extra = Png(3, 3, 34);
        LocalPost(6);
        QueueAttach(extra, [6]);
        _store.Process(_media);
        var asPost = Queue(extra);
        _store.Process(_media);
        Assert.Contains("extra file", Result(asPost).Error);
    }

    [Fact]
    public void Detaching_takes_the_file_off_one_post_and_keeps_the_file()
    {
        LocalPost(123);
        LocalPost(456);
        var data = Png(6, 4, 35);
        QueueAttach(data, [123, 456]);
        _store.Process(_media);
        var extras = new ExtraFilesStore(_db.Paths);

        Assert.True(extras.Detach(123, Md5(data)));

        Assert.Empty(extras.GetForPost(123));
        Assert.Single(extras.GetForPost(456));
        Assert.NotNull(extras.Get(Md5(data)));
        Assert.True(File.Exists(MediaPaths.Original(_media, Md5(data), "png")));
    }

    [Fact]
    public void The_md5_search_finds_a_post_by_any_of_its_files()
    {
        LocalPost(123, "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee");
        LocalPost(456);
        var data = Png(6, 4, 36);
        QueueAttach(data, [123]);
        _store.Process(_media);

        var search = new DownloadedPostSearch(_db.Paths);
        Assert.Equal([123L], search.Search("md5:eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee", 1, 50).Items.Select(i => i.Id).ToArray());
        Assert.Equal([123L], search.Search($"md5:{Md5(data)}", 1, 50).Items.Select(i => i.Id).ToArray());
    }

    [Fact]
    public void An_extra_file_can_be_chosen_as_the_main_one_and_the_choice_goes_with_it()
    {
        LocalPost(123);
        var first = Png(6, 4, 40);
        var second = Png(7, 5, 41);
        QueueAttach(first, [123]);
        QueueAttach(second, [123]);
        _store.Process(_media);
        var extras = new ExtraFilesStore(_db.Paths);

        Assert.Null(extras.GetMain(123)); // the post's own file is the default

        extras.SetMain(123, Md5(second));
        Assert.Equal(Md5(second), extras.GetMain(123));

        extras.SetMain(123, Md5(first)); // choosing another replaces the choice
        Assert.Equal(Md5(first), extras.GetMain(123));

        extras.SetMain(123, new string('9', 32)); // not a file of this post: back to the post's own
        Assert.Null(extras.GetMain(123));

        extras.SetMain(123, Md5(first));
        extras.SetMain(123, null);
        Assert.Null(extras.GetMain(123));

        extras.SetMain(123, Md5(first));
        extras.Detach(123, Md5(first)); // a detached file cannot stay the main one
        Assert.Null(extras.GetMain(123));
    }

    [Fact]
    public void The_listing_draws_a_post_from_its_main_file()
    {
        LocalPost(123, "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee");
        var data = Png(6, 4, 42);
        QueueAttach(data, [123]);
        _store.Process(_media);
        var search = new DownloadedPostSearch(_db.Paths);

        var before = search.GetPosts([123]).Single();
        Assert.Equal("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee", before.Md5);

        new ExtraFilesStore(_db.Paths).SetMain(123, Md5(data));
        var after = search.GetPosts([123]).Single();
        Assert.Equal((Md5(data), "png"), (after.Md5, after.FileExt));
        Assert.Equal(123, after.Id); // still the same post
        Assert.Equal([123L], search.Search("", 1, 50).Items.Select(i => i.Id).ToArray());

        new ExtraFilesStore(_db.Paths).SetMain(123, null);
        Assert.Equal("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee", search.GetPosts([123]).Single().Md5);
    }
}
