namespace SpankBank.Data.Downloads;

/// <summary>A post as the imported catalog (server.sqlite) knows it.</summary>
/// <param name="Expunged">The catalog keeps the post but the latest export no longer lists it (<c>PostsNotInExport</c>): the site has removed it altogether, whatever <see cref="IsDeleted"/> said when it was last listed.</param>
public sealed record CatalogPost(
    long Id,
    string Md5,
    string Ext,
    bool IsDeleted,
    int Rating,
    int Score,
    int? Width,
    int? Height,
    long? FileSize,
    string CreatedAt,
    string UpdatedAt,
    string TagString,
    string? Description,
    double? Duration,
    long? ParentId,
    string? Source = null,
    int FavCount = 0,
    bool Expunged = false);
