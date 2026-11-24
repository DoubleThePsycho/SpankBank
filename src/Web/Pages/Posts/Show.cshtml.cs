using SpankBank.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using SpankBank.Core.Models;
using SpankBank.Data.Downloads;
using SpankBank.Data.Repositories;
using SpankBank.Web.Services;

namespace SpankBank.Web.Pages.Posts;

public class ShowModel : PageModel
{
    private readonly DownloadedPostsRepository _downloaded;
    private readonly PostsRepository _catalog;
    private readonly TagsRepository _tags;
    private readonly DownloadedPostSearch _search;
    private readonly FavoritesRepository _favorites;
    private readonly LocalTagCounts _localCounts;
    private IReadOnlyDictionary<string, int> _localCountsOfPost = new Dictionary<string, int>();

    public ShowModel(DownloadedPostsRepository downloaded, PostsRepository catalog, TagsRepository tags, DownloadedPostSearch search, FavoritesRepository favorites, LocalTagCounts localCounts, DownloadStore downloads, ExtraFilesStore extras)
    {
        _extras = extras;
        _downloads = downloads;
        _localCounts = localCounts;
        _favorites = favorites;
        _search = search;
        _downloaded = downloaded;
        _catalog = catalog;
        _tags = tags;
    }

    private readonly DownloadStore _downloads;
    private readonly ExtraFilesStore _extras;

    /// <summary>The post as it is on this device, whichever of its files is shown (<see cref="Post"/> carries the shown file's md5, type and size).</summary>
    public DownloadedPostDetail PrimaryPost { get; private set; } = null!;

    /// <summary>Alternative files attached to the post, and the one being viewed (<c>?file=md5</c>), if any.</summary>
    public IReadOnlyList<ExtraFile> ExtraFiles { get; private set; } = [];
    public ExtraFile? ViewedExtra { get; private set; }

    /// <summary>Thumbnail of a file of this post: its preview if there is one, an image's own file otherwise, else null.</summary>
    public string? FileThumb(string md5, string ext)
    {
        if (md5.Length != 32) return null;
        if (System.IO.File.Exists(MediaPaths.Preview(SpankBankPaths.Current.MediaDir, md5))) return MediaPaths.PreviewUrl(md5);
        return ext is "jpg" or "jpeg" or "png" or "gif" or "webp" && System.IO.File.Exists(MediaPaths.Original(SpankBankPaths.Current.MediaDir, md5, ext)) ? MediaPaths.OriginalUrl(md5, ext) : null;
    }

    /// <summary>Takes an extra file off the post (the file itself stays on disk).</summary>
    public IActionResult OnPostDetach(long id, string md5)
    {
        _extras.Detach(id, md5);
        return RedirectToPage(new { id });
    }

    /// <summary>Why the site deleted the post, as looked up by the worker (null when unknown); markup of the site's text removed.</summary>
    public string? DeletionReason { get; private set; }

    /// <summary>The post was deleted on the site, or what is shown here is a restored copy.</summary>
    public bool ShowDeletedNotice => Extras?.IsDeleted == true || Post.Status is LocalPostStatus.Recovered or LocalPostStatus.SampleOnly;

    /// <summary>The file came from the user's own PC (an upload on a lost or pending post), original or edited.</summary>
    public bool ManualUpload => Post.Status == LocalPostStatus.Custom || Post.RestoredFrom == SpankBank.Data.Downloads.LocalImportStore.Source;

    /// <summary>What the sidebar's File line says.</summary>
    public string FileLabel => Post.Status switch
    {
        _ when ViewedExtra is not null => "Extra file",
        LocalPostStatus.Custom when Post.IsCustom => "Your own upload",
        LocalPostStatus.Custom => "Manual upload (edited)",
        LocalPostStatus.Recovered when ManualUpload => "Manual upload (original)",
        LocalPostStatus.Recovered => $"Recovered ({(Post.RestoredFrom is { Length: > 0 } from ? (from.StartsWith("the ", StringComparison.OrdinalIgnoreCase) ? from[4..] : from) : "Wayback Machine")})",
        LocalPostStatus.SampleOnly => "Sample only",
        _ => "Original",
    };

    /// <summary>"Restored original from Wayback Machine." (shown after "Post deleted:"), or null when nothing was restored.</summary>
    public string? RestoredNotice
    {
        get
        {
            var version = Post.Status == LocalPostStatus.SampleOnly || ShowingSample ? "sample" : Post.Status == LocalPostStatus.Recovered ? "original" : null;
            if (ManualUpload) return "Manual upload.";
            if (version is null) return null;
            // Earlier versions stored "the Wayback Machine"; the article is left out here to keep the line short.
            var from = Post.RestoredFrom is { Length: > 0 } stored ? (stored.StartsWith("the ", StringComparison.OrdinalIgnoreCase) ? stored[4..] : stored) : null;
            return from is null ? $"Restored {version}." : $"Restored {version} from {from}.";
        }
    }

    public DownloadedPostDetail Post { get; private set; } = null!;
    public PostCatalogExtras? Extras { get; private set; }

    /// <summary>The post's sources: the catalog's for a post of the site, the ones the user entered for their own.</summary>
    public IReadOnlyList<string> Sources
        => Post.IsCustom ? Post.Source?.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [] : Extras?.Sources ?? [];
    public IReadOnlyList<(string CssName, string Header, IReadOnlyList<TagInfo> Tags)> TagGroups { get; private set; } = [];
    public IReadOnlyList<long> ChildIds { get; private set; } = [];
    public bool ParentIsLocal { get; private set; }
    public IReadOnlyList<PoolNavItem> PoolNav { get; private set; } = [];
    /// <summary>Url of the search this post was reached from with a tag added, or excluded with a leading "-".</summary>
    public string SearchUrl(string tag) => "/posts?tags=" + Uri.EscapeDataString(((Query ?? "").Trim() + " " + tag).Trim());

    public bool IsFavorite { get; private set; }
    /// <summary>The search this post was reached from (?q=), shown in the search box to build on.</summary>
    public string? Query { get; private set; }
    /// <summary>The parent and children that are on this device, shown as thumbnails under the relationship notices.</summary>
    public IReadOnlyList<PostListItem> ParentPreview { get; private set; } = [];
    public IReadOnlyList<PostListItem> ChildPreview { get; private set; } = [];

    /// <summary>Posts linked to this one as related (alts, the same set): the ones on this device with their thumbnails, and the rest of the site's by id only.</summary>
    public IReadOnlyList<PostListItem> RelatedPreview { get; private set; } = [];
    public IReadOnlyList<long> RelatedOnline { get; private set; } = [];
    public int RelatedCount => RelatedPreview.Count + RelatedOnline.Count;
    /// <summary>URL of the downsized sample when the original is shown and a sample is on disk too (for the size selector).</summary>
    public string? SampleUrl { get; private set; }

    /// <summary>"image", "video" or "other": how the file is shown.</summary>
    public string MediaKind { get; private set; } = "other";
    /// <summary>URL of what to show, or null when no file is on disk.</summary>
    public string? MediaUrl { get; private set; }
    public bool ShowingSample { get; private set; }

    public IActionResult OnGet(long id)
    {
        var post = _downloaded.GetPost(id);
        if (post is null) return NotFound();

        Post = PrimaryPost = post;
        ExtraFiles = _extras.GetForPost(id);
        var wanted = Request.Query["file"].ToString();
        ViewedExtra = wanted.Length == 32 ? ExtraFiles.FirstOrDefault(f => string.Equals(f.Md5, wanted, StringComparison.OrdinalIgnoreCase)) : null;
        if (ViewedExtra is { } viewed)
            Post = post with { Md5 = viewed.Md5, FileExt = viewed.Ext, Width = viewed.Width, Height = viewed.Height, FileSize = viewed.FileSize };
        Extras = _catalog.GetExtras(id);
        DeletionReason = Extras?.IsDeleted == true && _downloads.GetDeletionReason(id) is { Length: > 0 } reason ? DeletionReasons.PlainText(reason) : null;
        ChildIds = _downloaded.GetChildIds(id);
        ParentIsLocal = post.ParentId is { } parent && _downloaded.Exists(parent);
        PoolNav = _search.GetPoolNavigation(id, long.TryParse(Request.Query.ContainsKey("pool_id") ? Request.Query["pool_id"] : Request.Query["pool"], out var poolId) ? poolId : null);
        Query = Request.Query["q"].ToString() is { Length: > 0 } q ? q : null;
        IsFavorite = _favorites.IsFavorite(id);
        ParentPreview = ParentIsLocal ? _search.GetPosts([post.ParentId!.Value]) : [];
        ChildPreview = _search.GetPosts(ChildIds).OrderBy(p => p.Id).ToList();
        var relatedIds = _downloaded.GetRelatedIds(id);
        RelatedPreview = _search.GetPosts(relatedIds).OrderByDescending(p => p.Id > 0).ThenBy(p => Math.Abs(p.Id)).ToList();
        var local = RelatedPreview.Select(p => p.Id).ToHashSet();
        RelatedOnline = relatedIds.Where(r => r > 0 && !local.Contains(r)).ToList(); // a custom post that is gone has no page anywhere
        BuildTagGroups();
        ChooseMedia();
        return Page();
    }

    /// <summary>How many posts on this device carry the tag (the sidebar's "local" column).</summary>
    public int LocalCount(string tag) => _localCountsOfPost.GetValueOrDefault(tag);

    private void BuildTagGroups()
    {
        var names = Post.TagString.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var known = _tags.GetTagInfo(names).ToDictionary(t => t.Name);
        _localCountsOfPost = _localCounts.Get(names);

        var groups = new List<(string, string, IReadOnlyList<TagInfo>)>();
        foreach (var (category, cssName, header) in TagCategories.SidebarOrder)
        {
            var inGroup = names
                .Select(name => known.TryGetValue(name, out var info) ? info : new TagInfo(name, 0, 0)) // not in the catalog: general
                .Where(info => info.Category == category)
                .OrderBy(info => info.Name, StringComparer.Ordinal)
                .ToList();
            if (inGroup.Count > 0) groups.Add((cssName, header, inGroup));
        }
        TagGroups = groups;
    }

    private void ChooseMedia()
    {
        var md5 = Post.Md5;
        if (md5.Length != 32) return;

        var original = MediaPaths.Original(SpankBankPaths.Current.MediaDir, md5, Post.FileExt);
        var sample = MediaPaths.Sample(SpankBankPaths.Current.MediaDir, md5);
        var isVideo = Post.FileExt is "webm" or "mp4";
        var isImage = Post.FileExt is "jpg" or "jpeg" or "png" or "gif" or "webp";

        if (System.IO.File.Exists(original))
        {
            MediaUrl = MediaPaths.OriginalUrl(md5, Post.FileExt);
            MediaKind = isVideo ? "video" : isImage ? "image" : Post.FileExt == "swf" ? "flash" : "other";
            if (isImage && System.IO.File.Exists(sample)) SampleUrl = MediaPaths.SampleUrl(md5);
        }
        else if (System.IO.File.Exists(sample))
        {
            MediaUrl = MediaPaths.SampleUrl(md5);
            MediaKind = "image";
            ShowingSample = true;
        }
    }

    public static string CountLabel(long count) => count switch
    {
        < 1_000 => count.ToString(),
        < 10_000 => $"{count / 1_000.0:0.0}k",
        < 1_000_000 => $"{count / 1_000}k",
        < 10_000_000 => $"{count / 1_000_000.0:0.0}m",
        _ => $"{count / 1_000_000}m",
    };

    public static string HumanSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} Bytes",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1024.0 / 1024:0.#} MB",
        _ => $"{bytes / 1024.0 / 1024 / 1024:0.#} GB",
    };
}
