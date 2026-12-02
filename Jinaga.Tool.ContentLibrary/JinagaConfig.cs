namespace Jinaga.Tool.ContentLibrary;

[FactType("Photos.Album")]
public record Album(User creator, string name);

[FactType("Photos.Photo")]
public record Photo(Album album, string contentHash, string mediaType);

[FactType("Photos.PhotoDeleted")]
public record PhotoDeleted(Photo photo);

/// <summary>
/// The class the tool looks for, in an application that stores objects.
///
/// Each builder is public and carries the same name as the method describing
/// it, which is the shape a Jinaga author reaches for: the client is created
/// with the builder while the tool reads the description. Content is declared
/// once, here, and both of those read it.
/// </summary>
public static class JinagaConfig
{
    public static string Authorization() => AuthorizationRules.Describe(Authorization);

    public static string Distribution() => DistributionRules.Describe(Distribution);

    public static string Purge() => PurgeConditions.Describe(Purge);

    public static string Content() => ContentRules.Describe(Content);

    public static AuthorizationRules Authorization(AuthorizationRules r) => r
        .Any<User>()
        .Type<Album>(album => album.creator)
        .Type<Photo>(photo => photo.album.creator)
        .Type<PhotoDeleted>(deleted => deleted.photo.album.creator);

    public static DistributionRules Distribution(DistributionRules r) => r
        .Share(Given<Album>.Match((album, facts) =>
            from photo in facts.OfType<Photo>()
            where photo.album == album
            select photo
        ))
        .With(album => album.creator);

    public static PurgeConditions Purge(PurgeConditions r) => r
        .Purge<Photo>().WhenExists<PhotoDeleted>(deleted => deleted.photo);

    public static ContentRules Content(ContentRules r) => r
        .Type<Photo>(
            photo => photo.contentHash,
            10485760,
            new[] { "image/jpeg", "image/png", "image/webp" },
            photo => photo.mediaType);
}
