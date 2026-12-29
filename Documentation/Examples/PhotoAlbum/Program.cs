using Jinaga;
using Jinaga.Content;
using Jinaga.Http;
using PhotoAlbum;

var port = Environment.GetEnvironmentVariable("PHOTO_ALBUM_PORT") is { Length: > 0 } value ? value : "8080";
var endpoint = new Uri($"http://localhost:{port}/jinaga");
var imagePath = Path.Combine(AppContext.BaseDirectory, "photo.png");

await using var member = CreateClient("member");
await using var outsider = CreateClient("outsider");

Console.WriteLine($"Using the replicator at {endpoint}");
var (memberUser, _) = await member.Login();
await outsider.Login();
Console.WriteLine("Logged in as two users: member and outsider.");

// The creator is not a member until a fact says so, and only a member may add or see photos.
var album = await member.Fact(new Album(memberUser, Guid.NewGuid().ToString()));
await member.Fact(new AlbumMember(album, memberUser));

string hash;
using (var image = File.OpenRead(imagePath))
{
    hash = await ContentHash.ComputeAsync(image);
}
var photo = await member.Fact(new Photo(album, hash, "image/png"));
Console.WriteLine("The member saved an album and a photo.");
Console.WriteLine();

using (var image = File.OpenRead(imagePath))
{
    var size = image.Length;
    await member.UploadContent(photo, image);
    Console.WriteLine($"Member uploads the image:   stored {size} bytes");
}

// The specification is the proof: it leads from the album to the photo, and the policy
// shares it with the album's members.
var result = await member.ReadContent(AlbumSpecifications.Photos, album, photo);
using (var content = result.Content)
using (var copy = new MemoryStream())
{
    // Reading to the end throws ContentHashMismatchException if the bytes do not match the hash.
    await content.CopyToAsync(copy);
    Console.WriteLine($"Member reads the image:     {copy.Length} bytes of {result.MediaType}, hash verified");
}

await ExpectRefusal("Outsider reads the image:  ", async () =>
{
    var refused = await outsider.ReadContent(AlbumSpecifications.Photos, album, photo);
    refused.Content.Dispose();
});

await ExpectRefusal("Outsider uploads the image:", async () =>
{
    using var upload = File.OpenRead(imagePath);
    await outsider.UploadContent(photo, upload);
});

JinagaClient CreateClient(string userName) => JinagaClient.Create(options =>
{
    options.HttpEndpoint = endpoint;
    options.HttpAuthenticationProvider = new DemoAuthentication(userName);
    options.Content = JinagaConfig.Content;
});

static async Task ExpectRefusal(string step, Func<Task> action)
{
    try
    {
        await action();
        Console.WriteLine($"{step} NOT REFUSED, which the policy should prevent");
        Environment.ExitCode = 1;
    }
    catch (ContentRefusedException refusal)
    {
        Console.WriteLine($"{step} {nameof(ContentRefusedException)}, code {refusal.Code}");
    }
}
