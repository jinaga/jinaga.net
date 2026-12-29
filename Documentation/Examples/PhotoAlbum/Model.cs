using Jinaga;

namespace PhotoAlbum;

[FactType("Photos.Album")]
public record Album(User creator, string identifier)
{
    public IQueryable<User> MemberUsers => Relation.Define(facts =>
        from membership in facts.OfType<AlbumMember>()
        where membership.album == this
        from user in facts.OfType<User>()
        where user == membership.member
        select user);
}

[FactType("Photos.Album.Member")]
public record AlbumMember(Album album, User member);

/// <summary>
/// Names an image by its content hash. The image itself is uploaded separately.
/// </summary>
[FactType("Photos.Photo")]
public record Photo(Album album, string contentHash, string mediaType);

public static class AlbumSpecifications
{
    /// <summary>
    /// The photos of an album. The policy shares this with the album's members, and a
    /// member passes the same specification to prove that they may read an image.
    /// </summary>
    public static readonly Specification<Album, Photo> Photos =
        Given<Album>.Match((album, facts) =>
            from photo in facts.OfType<Photo>()
            where photo.album == album
            select photo);
}
