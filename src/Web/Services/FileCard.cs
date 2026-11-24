namespace SpankBank.Web.Services;

/// <summary>One file of a post on the post page, drawn as a post card.</summary>
/// <param name="Md5OnSite">What the site has: "Original" (the file the site still has is the post's own), "Current replacement", or "Original (replaced)"; null when nothing is known or it does not apply.</param>
/// <param name="IsMain">The file the post page shows by default.</param>
/// <param name="IsViewed">The file shown right now.</param>
public sealed record FileCard(long PostId, string Md5, string Ext, int? Width, int? Height, string? Label, bool IsOwn, string? Md5OnSite,
    bool IsMain, bool IsViewed, string? Thumb, int Rating);
