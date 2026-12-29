using Jinaga;

namespace PhotoAlbum;

/// <summary>
/// The rules of the application. Jinaga.Tool calls the methods without parameters to
/// write the replicator's policy, and the client is created with the content builder.
/// </summary>
public static class JinagaConfig
{
    public static string Authorization() => AuthorizationRules.Describe(Authorization);
    public static string Distribution() => DistributionRules.Describe(Distribution);
    public static string Content() => ContentRules.Describe(Content);

    public static AuthorizationRules Authorization(AuthorizationRules r) => r
        .Any<User>()
        .Type<Album>(album => album.creator)
        .Type<AlbumMember>(membership => membership.album.creator)
        .Type<Photo>((photo, facts) =>
            from album in facts.OfType<Album>()
            where album == photo.album
            from user in album.MemberUsers
            select user);

    public static DistributionRules Distribution(DistributionRules r) => r
        .Share(AlbumSpecifications.Photos)
        .With(Given<Album>.Match(album => album.MemberUsers));

    public static ContentRules Content(ContentRules r) => r
        .Type<Photo>(
            photo => photo.contentHash,
            10485760,
            photo => photo.mediaType,
            "image/jpeg", "image/png", "image/webp");
}
