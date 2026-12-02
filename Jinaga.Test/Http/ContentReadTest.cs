using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using Jinaga.Content;
using Jinaga.Http;
using Jinaga.Test.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using HttpStreamContent = System.Net.Http.StreamContent;
using WebClient = Jinaga.Http.WebClient;

namespace Jinaga.Test.Http;

/// <summary>
/// Verifies the request <see cref="HttpConnection.PostStringExpectingStream"/> puts on the wire
/// to read the object of a content-bearing fact, and how it classifies the replicator's answer.
/// The replicator's side of this contract is jinaga/jinaga-server#283.
///
/// What <see cref="JinagaClient"/> adds above the request — the declaration lookup, the proof it
/// builds, and the hash it checks the bytes against — is driven in
/// <see cref="ClientContentReadTest"/>.
/// </summary>
public class ContentReadTest
{
    private static readonly Uri ReplicatorUrl = new Uri("https://replicator.example.com/");

    private const string FactType = "Photos.Photo";

    /// <summary>
    /// A base-64 hash carries <c>/</c> and <c>+</c>, which is why the hash is percent-encoded
    /// rather than put in the path as it stands.
    /// </summary>
    private const string HashWithDelimiters = "uQ/Wt+HfLKQ=";

    private const string Proof = "let album: Photos.Album = #abc123#\n(album: Photos.Album) {\n}\n";

    private static readonly byte[] ObjectBytes = Encoding.UTF8.GetBytes("the bytes of a photograph");

    [Fact]
    public async Task ReadContent_PostsTheProofUnderTheFactTypeAndTheEncodedHash()
    {
        var harness = GivenHarness(ServesTheObject("image/jpeg"));

        var result = await harness.WebClient.ReadContent(
            FactType, HashWithDelimiters, Proof, CancellationToken.None);
        result.Content.Dispose();

        harness.Handler.Requests.Should().Equal(
            $"POST /content/{FactType}/uQ%2FWt%2BHfLKQ%3D/read");
        harness.Bodies.Should().Equal(Proof);
    }

    [Fact]
    public async Task ReadContent_ReadsBackTheBytesAndTheMediaTypeTheResponseDeclared()
    {
        var harness = GivenHarness(ServesTheObject("image/webp"));

        var result = await harness.WebClient.ReadContent(
            FactType, HashWithDelimiters, Proof, CancellationToken.None);

        result.MediaType.Should().Be("image/webp");
        using var served = new MemoryStream();
        await result.Content.CopyToAsync(served);
        served.ToArray().Should().Equal(ObjectBytes);
        result.Content.Dispose();
    }

    /// <summary>
    /// The object arrives as the caller reads it. An implementation that collected the response
    /// body before returning would answer the same bytes, and could not serve an object larger
    /// than memory, so the distinction is what this test holds: nothing has been read from the
    /// response when the call returns.
    /// </summary>
    [Fact]
    public async Task ReadContent_LeavesTheObjectUnreadUntilItsReaderReadsIt()
    {
        var body = new CountingStream(ObjectBytes);
        var harness = GivenHarness((request, index) => Serving(body, "image/jpeg"));

        var result = await harness.WebClient.ReadContent(
            FactType, HashWithDelimiters, Proof, CancellationToken.None);

        body.BytesRead.Should().Be(0);

        using var served = new MemoryStream();
        await result.Content.CopyToAsync(served);
        body.BytesRead.Should().Be(ObjectBytes.Length);
        result.Content.Dispose();
    }

    /// <summary>
    /// Disposing the stream releases the response it holds open.
    /// </summary>
    [Fact]
    public async Task ReadContent_ClosesTheResponse_WhenItsStreamIsDisposed()
    {
        var body = new CountingStream(ObjectBytes);
        var harness = GivenHarness((request, index) => Serving(body, "image/jpeg"));

        var result = await harness.WebClient.ReadContent(
            FactType, HashWithDelimiters, Proof, CancellationToken.None);
        result.Content.Dispose();

        body.Disposed.Should().BeTrue();
    }

    public static TheoryData<HttpStatusCode, string> RefusalStatuses => new TheoryData<HttpStatusCode, string>
    {
        { HttpStatusCode.BadRequest, "bad_request" },
        { HttpStatusCode.Forbidden, "forbidden" },
        { HttpStatusCode.NotFound, "not_uploaded" }
    };

    [Theory]
    [MemberData(nameof(RefusalStatuses))]
    public async Task ReadContent_ThrowsContentRefusedCarryingTheCode_WhenTheReplicatorRefuses(
        HttpStatusCode status, string code)
    {
        string body = $"{{\"code\":\"{code}\"}}";
        var harness = GivenHarness((request, index) => Response(status, body));

        Func<Task> read = () => harness.WebClient.ReadContent(
            FactType, HashWithDelimiters, Proof, CancellationToken.None);

        var thrown = await read.Should().ThrowAsync<ContentRefusedException>();
        thrown.Which.Code.Should().Be(code);
        thrown.Which.StatusCode.Should().Be(status);
        thrown.Which.Body.Should().Be(body);
    }

    /// <summary>
    /// A 403 on a request for facts is a <see cref="ForbiddenException"/>, and a 404 whose body
    /// is <c>feed_not_found</c> is a <see cref="FeedNotFoundException"/>. A refused read is
    /// neither of those, because the vocabulary it is refused in is its own.
    /// </summary>
    [Fact]
    public async Task ReadContent_DoesNotThrowTheExceptionsAFactRequestWouldYield()
    {
        var harness = GivenHarness((request, index) =>
            Response(HttpStatusCode.Forbidden, "{\"code\":\"forbidden\"}"));

        Func<Task> read = () => harness.WebClient.ReadContent(
            FactType, HashWithDelimiters, Proof, CancellationToken.None);

        var thrown = await read.Should().ThrowAsync<ContentRefusedException>();
        thrown.Which.Should().NotBeAssignableTo<ForbiddenException>();
    }

    [Fact]
    public async Task ReadContent_SendsTheProofAgain_WhenTheCredentialWasStale()
    {
        bool alreadyRefused = false;
        var harness = GivenHarness((request, index) =>
        {
            if (!alreadyRefused)
            {
                alreadyRefused = true;
                return Response(HttpStatusCode.Unauthorized, "{\"code\":\"unauthenticated\"}");
            }
            return ServesTheObject("image/jpeg")(request, index);
        });

        var result = await harness.WebClient.ReadContent(
            FactType, HashWithDelimiters, Proof, CancellationToken.None);

        harness.ReauthenticateCount.Should().Be(1);
        harness.Bodies.Should().Equal(Proof, Proof);
        using var served = new MemoryStream();
        await result.Content.CopyToAsync(served);
        served.ToArray().Should().Equal(ObjectBytes);
        result.Content.Dispose();
    }

    private static Func<HttpRequestMessage, int, HttpResponseMessage> ServesTheObject(string mediaType) =>
        (request, index) => Serving(new MemoryStream(ObjectBytes), mediaType);

    private static HttpResponseMessage Serving(Stream body, string mediaType)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new HttpStreamContent(body)
        };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        return response;
    }

    private static HttpResponseMessage Response(HttpStatusCode status, string body) =>
        new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };

    private static Harness GivenHarness(Func<HttpRequestMessage, int, HttpResponseMessage> respond)
    {
        var harness = new Harness();
        harness.Handler = new FakeHttpMessageHandler((request, index) =>
        {
            if (request.Content != null)
            {
                harness.Bodies.Add(request.Content.ReadAsStringAsync().GetAwaiter().GetResult());
            }
            return respond(request, index);
        });
        var connection = new HttpConnection(
            harness.Handler,
            ReplicatorUrl,
            NullLoggerFactory.Instance,
            headers => { },
            () =>
            {
                harness.ReauthenticateCount++;
                return Task.FromResult(JinagaAuthenticationState.Authenticated);
            },
            state => { },
            new RetryConfiguration { Enabled = false });
        harness.WebClient = new WebClient(connection);
        return harness;
    }

    private sealed class Harness
    {
        public FakeHttpMessageHandler Handler { get; set; } = null!;
        public WebClient WebClient { get; set; } = null!;
        public int ReauthenticateCount { get; set; }
        public List<string> Bodies { get; } = new List<string>();
    }

    /// <summary>
    /// Reads like a response body still arriving: it reports how much of it has been read, and
    /// whether it was closed.
    /// </summary>
    private sealed class CountingStream : Stream
    {
        private readonly MemoryStream inner;

        public CountingStream(byte[] bytes)
        {
            inner = new MemoryStream(bytes);
        }

        public int BytesRead { get; private set; }
        public bool Disposed { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = inner.Read(buffer, offset, count);
            BytesRead += read;
            return read;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            int read = await inner.ReadAsync(buffer, offset, count, cancellationToken);
            BytesRead += read;
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int read = await inner.ReadAsync(buffer, cancellationToken);
            BytesRead += read;
            return read;
        }

        public override void Flush() => inner.Flush();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}
