using System.Collections.Immutable;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using Jinaga.Http;
using Jinaga.Projections;
using Jinaga.Test.Fakes;
using Jinaga.Test.Model.Photos;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jinaga.Test.Http;

/// <summary>
/// Verifies what <see cref="JinagaClient.UploadContent{TFact}"/> adds above the request itself:
/// that it finds the fact's declaration before it contacts the replicator, that the fact is sent
/// before its object, and that the object is sent as the media type the fact names.
///
/// The request on the wire, the percent-encoding of the hash, and the classification of every
/// refusal are driven directly in <see cref="ContentUploadTest"/>, over the same connection.
/// </summary>
public class ClientContentUploadTest
{
    private const int DelayLongerThanAnyTest = 60000;

    private static readonly Uri ReplicatorUrl = new Uri("https://replicator.example.com/");

    private static readonly byte[] ObjectBytes = Encoding.UTF8.GetBytes("the bytes of a photograph");

    /// <summary>
    /// Declares the photo, naming both the hash field and the media type field, and leaves the
    /// thumbnail undeclared so that one client can show both answers.
    /// </summary>
    private static ContentRules DeclarePhoto(ContentRules rules) => rules
        .Type<Photo>(photo => photo.contentHash, 10485760, photo => photo.mediaType, "image/jpeg", "image/png");

    /// <summary>
    /// Declares the thumbnail stating no media type, which is the case that sends the default.
    /// </summary>
    private static ContentRules DeclareThumbnail(ContentRules rules) => rules
        .Type<Thumbnail>(thumbnail => thumbnail.contentHash, 65536);

    /// <summary>
    /// Declares the caption with a constant media type, which the fact does not carry, so the
    /// Content-Type can only have come from the declaration.
    /// </summary>
    private static ContentRules DeclareCaption(ContentRules rules) => rules
        .Type<Caption>(caption => caption.contentHash, 1048576, "application/pdf")
        .Type<Photo>(photo => photo.contentHash, 10485760, photo => photo.mediaType);

    [Fact]
    public async Task UploadContent_PutsTheObjectAfterTheFactItself()
    {
        var harness = GivenHarness(DeclarePhoto);
        var photo = await GivenPhoto(harness.Client, "image/png");

        await harness.Client.UploadContent(photo, new MemoryStream(ObjectBytes), CancellationToken.None);

        harness.Handler.Requests.Should().Equal(
            "OPTIONS /save",
            "POST /save",
            $"PUT /content/Photos.Photo/{Uri.EscapeDataString(harness.Client.Hash(photo))}");
    }

    [Fact]
    public async Task UploadContent_SendsTheObjectAsTheMediaTypeTheFactNames()
    {
        var harness = GivenHarness(DeclarePhoto);
        var photo = await GivenPhoto(harness.Client, "image/png");

        await harness.Client.UploadContent(photo, new MemoryStream(ObjectBytes), CancellationToken.None);

        harness.PutMediaType.Should().Be("image/png");
        harness.PutBody.Should().Equal(ObjectBytes);
    }

    [Fact]
    public async Task UploadContent_SendsTheObjectAsAnOctetStream_WhenTheDeclarationStatesNoMediaType()
    {
        var harness = GivenHarness(DeclareThumbnail);
        var photo = await GivenPhoto(harness.Client, "image/png");
        var thumbnail = await harness.Client.Fact(new Thumbnail(photo, "---THUMBNAIL HASH---"));

        await harness.Client.UploadContent(thumbnail, new MemoryStream(ObjectBytes), CancellationToken.None);

        harness.PutMediaType.Should().Be("application/octet-stream");
    }

    /// <summary>
    /// A constant declaration states the media type itself. The caption fact carries no media
    /// type field at all, so the only value that could reach the header is the declared
    /// constant; before the media-type clause replaced the <c>mediaTypes</c> line, no
    /// declaration could state one and the object went as application/octet-stream.
    /// </summary>
    [Fact]
    public async Task UploadContent_SendsTheDeclaredConstant_WhenTheDeclarationStatesOne()
    {
        var harness = GivenHarness(DeclareCaption);
        var photo = await GivenPhoto(harness.Client, "image/png");
        var caption = await harness.Client.Fact(new Caption(photo, "---CAPTION HASH---"));

        await harness.Client.UploadContent(caption, new MemoryStream(ObjectBytes), CancellationToken.None);

        harness.PutMediaType.Should().Be("application/pdf");
        harness.PutBody.Should().Equal(ObjectBytes);
    }

    /// <summary>
    /// The constant belongs to the type that declared it, so a photo uploaded by the same
    /// client still goes as the media type its own fact names.
    /// </summary>
    [Fact]
    public async Task UploadContent_SendsTheFactsMediaType_ForAnotherTypeOfTheSameClient()
    {
        var harness = GivenHarness(DeclareCaption);
        var photo = await GivenPhoto(harness.Client, "image/png");

        await harness.Client.UploadContent(photo, new MemoryStream(ObjectBytes), CancellationToken.None);

        harness.PutMediaType.Should().Be("image/png");
    }

    [Fact]
    public async Task UploadContent_ThrowsWithoutSendingAnything_WhenTheFactsTypeWasNotDeclared()
    {
        var harness = GivenHarness(DeclarePhoto);
        var photo = await GivenPhoto(harness.Client, "image/png");
        var thumbnail = await harness.Client.Fact(new Thumbnail(photo, "---THUMBNAIL HASH---"));

        Func<Task> upload = () => harness.Client.UploadContent(
            thumbnail, new MemoryStream(ObjectBytes), CancellationToken.None);

        var thrown = await upload.Should().ThrowAsync<InvalidOperationException>();
        thrown.Which.Message.Should().Contain("Photos.Thumbnail");
        harness.Handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task UploadContent_ThrowsWithoutSendingAnything_WhenNoTypeWasDeclaredAtAll()
    {
        var harness = GivenHarness(content: null);
        var photo = await GivenPhoto(harness.Client, "image/png");

        Func<Task> upload = () => harness.Client.UploadContent(
            photo, new MemoryStream(ObjectBytes), CancellationToken.None);

        var thrown = await upload.Should().ThrowAsync<InvalidOperationException>();
        thrown.Which.Message.Should().Contain("Photos.Photo");
        harness.Handler.Requests.Should().BeEmpty();
    }

    /// <summary>
    /// The refusal reaches the caller rather than being reported as a completed upload.
    /// </summary>
    [Fact]
    public async Task UploadContent_ThrowsTheReplicatorsRefusal_WhenTheObjectIsRefused()
    {
        var harness = GivenHarness(DeclarePhoto, refuseThePut: true);
        var photo = await GivenPhoto(harness.Client, "image/png");

        Func<Task> upload = () => harness.Client.UploadContent(
            photo, new MemoryStream(ObjectBytes), CancellationToken.None);

        var thrown = await upload.Should().ThrowAsync<ContentRefusedException>();
        thrown.Which.Code.Should().Be("too_large");
    }

    private static async Task<Photo> GivenPhoto(JinagaClient client, string mediaType)
    {
        var creator = await client.Fact(new User("---FAKE PUBLIC KEY---"));
        var album = await client.Fact(new Album(creator, "Grand Canyon"));
        return await client.Fact(new Photo(album, "---CONTENT HASH---", mediaType));
    }

    private static Harness GivenHarness(
        Func<ContentRules, ContentRules>? content,
        bool refuseThePut = false)
    {
        var harness = new Harness();
        harness.Handler = new FakeHttpMessageHandler((request, index) =>
        {
            if (request.Method == HttpMethod.Options)
            {
                var options = Response(HttpStatusCode.OK, "");
                options.Headers.Add("Accept-Post", "application/x-jinaga-graph-v1");
                return options;
            }
            if (request.Method == HttpMethod.Put)
            {
                harness.PutBody = request.Content!.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                harness.PutMediaType = request.Content.Headers.ContentType?.MediaType;
                return refuseThePut
                    ? Response(HttpStatusCode.RequestEntityTooLarge, "{\"code\":\"too_large\"}")
                    : Response(HttpStatusCode.Created, "{\"code\":\"stored\"}");
            }
            return Response(HttpStatusCode.Created, "");
        });
        var network = new HttpNetwork(
            harness.Handler,
            ReplicatorUrl,
            null,
            NullLoggerFactory.Instance,
            new RetryConfiguration { Enabled = false });
        var options = new JinagaClientOptions
        {
            Content = content,
            QueueProcessingDelay = DelayLongerThanAnyTest
        };
        harness.Client = new JinagaClient(
            new PersistentMemoryStore(),
            network,
            ImmutableList<Specification>.Empty,
            NullLoggerFactory.Instance,
            options);
        return harness;
    }

    private static HttpResponseMessage Response(HttpStatusCode status, string body) =>
        new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };

    private sealed class Harness
    {
        public FakeHttpMessageHandler Handler { get; set; } = null!;
        public JinagaClient Client { get; set; } = null!;
        public byte[]? PutBody { get; set; }
        public string? PutMediaType { get; set; }
    }
}
