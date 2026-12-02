using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using Jinaga.Content;
using Jinaga.Facts;
using Jinaga.Http;
using Jinaga.Projections;
using Jinaga.Test.Fakes;
using Jinaga.Test.Model.Photos;
using Microsoft.Extensions.Logging.Abstractions;
using HttpStreamContent = System.Net.Http.StreamContent;

namespace Jinaga.Test.Http;

/// <summary>
/// Verifies what <see cref="JinagaClient.ReadContent{TGiven, TFact}"/> adds above the request
/// itself: that it finds the fact's declaration before it contacts the replicator, that the proof
/// it posts is the text a feed registration sends, and that the bytes it hands back are checked
/// against the hash the fact names.
///
/// The request on the wire, the percent-encoding of the hash, the streaming, and the
/// classification of every refusal are driven directly in <see cref="ContentReadTest"/>, over the
/// same connection.
/// </summary>
public class ClientContentReadTest
{
    private const int DelayLongerThanAnyTest = 60000;

    private static readonly Uri ReplicatorUrl = new Uri("https://replicator.example.com/");

    private static readonly byte[] ObjectBytes = Encoding.UTF8.GetBytes("the bytes of a photograph");

    /// <summary>
    /// A specification that reads the photos of an album. Its results are what the replicator
    /// checks the distribution rules against, so this is also the proof that the caller may read
    /// one of those photos' objects.
    /// </summary>
    private static readonly Specification<Album, Photo> PhotosInAlbum =
        Given<Album>.Match((album, facts) =>
            from photo in facts.OfType<Photo>()
            where photo.album == album
            select photo);

    /// <summary>
    /// The same proof, starting from the creator as well as the album.
    /// </summary>
    private static readonly Specification<User, Album, Photo> PhotosOfCreatorInAlbum =
        Given<User, Album>.Match((creator, album, facts) =>
            from photo in facts.OfType<Photo>()
            where photo.album == album && photo.album.creator == creator
            select photo);

    /// <summary>
    /// A proof whose results are thumbnails rather than photos. The fact handed to a read has to
    /// be of the type its proof projects, so a thumbnail needs a thumbnail's proof.
    /// </summary>
    private static readonly Specification<Album, Thumbnail> ThumbnailsInAlbum =
        Given<Album>.Match((album, facts) =>
            from thumbnail in facts.OfType<Thumbnail>()
            where thumbnail.photo.album == album
            select thumbnail);

    private static ContentRules DeclarePhoto(ContentRules rules) => rules
        .Type<Photo>(photo => photo.contentHash, 10485760, new[] { "image/jpeg", "image/png" }, photo => photo.mediaType);

    /// <summary>
    /// The proof that reaches the replicator is the one a feeds request for the same
    /// specification carries, so a specification is registered as a feed and proves access to an
    /// object in one spelling rather than two.
    ///
    /// <para>
    /// The second assertion is what keeps the first from being vacuous. A specification's public
    /// descriptive string carries the projection the replicator does not take, so the two
    /// renderings differ, and an implementation that posted the descriptive string would satisfy
    /// a test that only compared the body to itself.
    /// </para>
    /// </summary>
    [Fact]
    public async Task ReadContent_PostsTheProofAFeedsRequestWouldSend()
    {
        var harness = await GivenHarness(DeclarePhoto);

        var result = await harness.Client.ReadContent(
            PhotosInAlbum, harness.Album, harness.Photo, CancellationToken.None);
        result.Content.Dispose();

        var givenTuple = FactReferenceTuple.Empty
            .Add(PhotosInAlbum.Givens[0].Label.Name, harness.Client.Graph(harness.Album).Last);
        string declared = HttpNetwork.CreateFeedsRequest(givenTuple, PhotosInAlbum);

        harness.Bodies.Should().Equal(declared);
        declared.Should().NotBe(PhotosInAlbum.ToDescriptiveString(harness.Album));
    }

    /// <summary>
    /// Reading an object sends nothing but the request for it. The fact it names was written by
    /// whoever uploaded the object, so there is no queue to push first.
    /// </summary>
    [Fact]
    public async Task ReadContent_SendsOneRequest()
    {
        var harness = await GivenHarness(DeclarePhoto);

        var result = await harness.Client.ReadContent(
            PhotosInAlbum, harness.Album, harness.Photo, CancellationToken.None);
        result.Content.Dispose();

        harness.Handler.Requests.Should().Equal(
            $"POST /content/Photos.Photo/{Uri.EscapeDataString(harness.Client.Hash(harness.Photo))}/read");
    }

    [Fact]
    public async Task ReadContent_ReadsTheObjectToTheEnd_WhenItHashesToWhatTheFactNames()
    {
        var harness = await GivenHarness(DeclarePhoto, servedMediaType: "image/png");

        var result = await harness.Client.ReadContent(
            PhotosInAlbum, harness.Album, harness.Photo, CancellationToken.None);

        result.MediaType.Should().Be("image/png");
        using var served = new MemoryStream();
        await result.Content.CopyToAsync(served);
        served.ToArray().Should().Equal(ObjectBytes);
        result.Content.Dispose();
    }

    /// <summary>
    /// A read that asks for no bytes gets none back, and that is not the end of the stream. A
    /// caller that probes with an empty buffer partway through still reads the rest of the object
    /// and has it verified at the real end.
    /// </summary>
    [Fact]
    public async Task ReadContent_ReadsOnPastAZeroLengthRead_WhenItHashesToWhatTheFactNames()
    {
        var harness = await GivenHarness(DeclarePhoto);

        var result = await harness.Client.ReadContent(
            PhotosInAlbum, harness.Album, harness.Photo, CancellationToken.None);

        var buffer = new byte[ObjectBytes.Length];
        int first = result.Content.Read(buffer, 0, 5);
        result.Content.Read(buffer, first, 0).Should().Be(0);
        using var served = new MemoryStream();
        served.Write(buffer, 0, first);
        result.Content.CopyTo(served);
        served.ToArray().Should().Equal(ObjectBytes);
        result.Content.Dispose();
    }

    /// <summary>
    /// The same probe through both asynchronous overloads: an empty <see cref="Memory{T}"/> and
    /// an array with a count of zero.
    /// </summary>
    [Fact]
    public async Task ReadContent_ReadsOnPastAZeroLengthAsyncRead_WhenItHashesToWhatTheFactNames()
    {
        var harness = await GivenHarness(DeclarePhoto);

        var result = await harness.Client.ReadContent(
            PhotosInAlbum, harness.Album, harness.Photo, CancellationToken.None);

        var buffer = new byte[ObjectBytes.Length];
        int first = await result.Content.ReadAsync(buffer, 0, 5, CancellationToken.None);
        (await result.Content.ReadAsync(Memory<byte>.Empty, CancellationToken.None)).Should().Be(0);
        (await result.Content.ReadAsync(buffer, first, 0, CancellationToken.None)).Should().Be(0);
        using var served = new MemoryStream();
        served.Write(buffer, 0, first);
        await result.Content.CopyToAsync(served);
        served.ToArray().Should().Equal(ObjectBytes);
        result.Content.Dispose();
    }

    /// <summary>
    /// The bytes are refused at the end of the stream, after every one of them has been handed
    /// over, because nothing is buffered whole and the digest is not known until the last byte
    /// has been read.
    ///
    /// <para>
    /// The response carries the <c>ETag</c> a replicator serving the right object would send, so
    /// an implementation that compared the fact's hash to the <c>ETag</c> rather than to the
    /// bytes passes the previous test and fails this one.
    /// </para>
    /// </summary>
    [Fact]
    public async Task ReadContent_ThrowsOnTheReadThatReachesTheEnd_WhenOneByteWasChanged()
    {
        var altered = (byte[])ObjectBytes.Clone();
        altered[altered.Length / 2] ^= 0xFF;
        var harness = await GivenHarness(DeclarePhoto, servedBytes: altered);

        var result = await harness.Client.ReadContent(
            PhotosInAlbum, harness.Album, harness.Photo, CancellationToken.None);

        var buffer = new byte[7];
        int handedOver = 0;
        Func<Task> readToEnd = async () =>
        {
            int read;
            while ((read = await result.Content.ReadAsync(buffer, 0, buffer.Length, CancellationToken.None)) > 0)
            {
                handedOver += read;
            }
        };

        var thrown = await readToEnd.Should().ThrowAsync<ContentHashMismatchException>();
        handedOver.Should().Be(altered.Length);
        thrown.Which.FactType.Should().Be("Photos.Photo");
        thrown.Which.ExpectedHash.Should().Be(harness.Photo.contentHash);
        thrown.Which.ActualHash.Should().Be(await ContentHash.ComputeAsync(new MemoryStream(altered)));
        result.Content.Dispose();
    }

    [Fact]
    public async Task ReadContent_ThrowsWithoutSendingAnything_WhenTheFactsTypeWasNotDeclared()
    {
        var harness = await GivenHarness(DeclarePhoto);
        var thumbnail = await harness.Client.Fact(new Thumbnail(harness.Photo, "---THUMBNAIL HASH---"));

        Func<Task> read = () => harness.Client.ReadContent(
            ThumbnailsInAlbum, harness.Album, thumbnail, CancellationToken.None);

        var thrown = await read.Should().ThrowAsync<InvalidOperationException>();
        thrown.Which.Message.Should().Contain("Photos.Thumbnail");
        harness.Handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task ReadContent_ThrowsWithoutSendingAnything_WhenNoTypeWasDeclaredAtAll()
    {
        var harness = await GivenHarness(content: null);

        Func<Task> read = () => harness.Client.ReadContent(
            PhotosInAlbum, harness.Album, harness.Photo, CancellationToken.None);

        var thrown = await read.Should().ThrowAsync<InvalidOperationException>();
        thrown.Which.Message.Should().Contain("Photos.Photo");
        harness.Handler.Requests.Should().BeEmpty();
    }

    public static TheoryData<HttpStatusCode, string> RefusalStatuses => new TheoryData<HttpStatusCode, string>
    {
        { HttpStatusCode.Forbidden, "forbidden" },
        { HttpStatusCode.NotFound, "not_uploaded" }
    };

    [Theory]
    [MemberData(nameof(RefusalStatuses))]
    public async Task ReadContent_ThrowsTheReplicatorsRefusal_WhenTheObjectIsRefused(
        HttpStatusCode status, string code)
    {
        var harness = await GivenHarness(DeclarePhoto, refusal: (status, code));

        Func<Task> read = () => harness.Client.ReadContent(
            PhotosInAlbum, harness.Album, harness.Photo, CancellationToken.None);

        var thrown = await read.Should().ThrowAsync<ContentRefusedException>();
        thrown.Which.Code.Should().Be(code);
        thrown.Which.StatusCode.Should().Be(status);
    }

    /// <summary>
    /// A proof that starts from two facts declares both of them, and is otherwise the request a
    /// feeds request for that specification sends.
    /// </summary>
    [Fact]
    public async Task ReadContent_PostsAProofThatDeclaresBothOfItsGivens()
    {
        var harness = await GivenHarness(DeclarePhoto);

        var result = await harness.Client.ReadContent(
            PhotosOfCreatorInAlbum, harness.Creator, harness.Album, harness.Photo, CancellationToken.None);
        result.Content.Dispose();

        var givenTuple = FactReferenceTuple.Empty
            .Add(PhotosOfCreatorInAlbum.Givens[0].Label.Name, harness.Client.Graph(harness.Creator).Last)
            .Add(PhotosOfCreatorInAlbum.Givens[1].Label.Name, harness.Client.Graph(harness.Album).Last);
        string declared = HttpNetwork.CreateFeedsRequest(givenTuple, PhotosOfCreatorInAlbum);

        harness.Bodies.Should().Equal(declared);
        declared.Should().NotBe(PhotosOfCreatorInAlbum.ToDescriptiveString(harness.Creator, harness.Album));
    }

    private static async Task<Harness> GivenHarness(
        Func<ContentRules, ContentRules>? content,
        string servedMediaType = "image/jpeg",
        byte[]? servedBytes = null,
        (HttpStatusCode status, string code)? refusal = null)
    {
        byte[] bytes = servedBytes ?? ObjectBytes;
        string declaredHash = await ContentHash.ComputeAsync(new MemoryStream(ObjectBytes));

        var harness = new Harness();
        harness.Handler = new FakeHttpMessageHandler((request, index) =>
        {
            if (request.Content != null)
            {
                harness.Bodies.Add(request.Content.ReadAsStringAsync().GetAwaiter().GetResult());
            }
            if (refusal != null)
            {
                return new HttpResponseMessage(refusal.Value.status)
                {
                    Content = new StringContent(
                        $"{{\"code\":\"{refusal.Value.code}\"}}", Encoding.UTF8, "application/json")
                };
            }
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new HttpStreamContent(new MemoryStream(bytes))
            };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue(servedMediaType);
            // The ETag always names the hash the fact declares, whatever bytes are served.
            // That is what a replicator serving the right object sends, so a client that
            // checked this instead of the bytes would see nothing wrong.
            response.Headers.TryAddWithoutValidation("ETag", $"\"{declaredHash}\"");
            return response;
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

        harness.Creator = await harness.Client.Fact(new User("---FAKE PUBLIC KEY---"));
        harness.Album = await harness.Client.Fact(new Album(harness.Creator, "Grand Canyon"));
        harness.Photo = await harness.Client.Fact(new Photo(harness.Album, declaredHash, servedMediaType));
        return harness;
    }

    private sealed class Harness
    {
        public FakeHttpMessageHandler Handler { get; set; } = null!;
        public JinagaClient Client { get; set; } = null!;
        public List<string> Bodies { get; } = new List<string>();
        public User Creator { get; set; } = null!;
        public Album Album { get; set; } = null!;
        public Photo Photo { get; set; } = null!;
    }
}
