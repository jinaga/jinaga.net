namespace Jinaga.Test.Model.Photos
{
    [FactType("Photos.Album")]
    record Album(User creator, string name);

    [FactType("Photos.Photo")]
    record Photo(Album album, string contentHash, string mediaType);

    [FactType("Photos.Thumbnail")]
    record Thumbnail(Photo photo, string contentHash);
}
