namespace Jinaga.Test.Model.Photos
{
    [FactType("Photos.Album")]
    record Album(User creator, string name);

    [FactType("Photos.Photo")]
    record Photo(Album album, string contentHash, string mediaType);

    [FactType("Photos.Thumbnail")]
    record Thumbnail(Photo photo, string contentHash);

    /// <summary>
    /// Carries an object of one media type, which every caption has, so the fact names
    /// none. This is the type the constant form of a content declaration is written for.
    /// </summary>
    [FactType("Photos.Caption")]
    record Caption(Photo photo, string contentHash);

    /// <summary>
    /// Carries an object whose media type the fact names, with no list limiting it.
    /// </summary>
    [FactType("Photos.Attachment")]
    record Attachment(Album album, string contentHash, string mediaType);
}
