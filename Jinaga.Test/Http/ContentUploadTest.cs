using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Jinaga.Http;
using Jinaga.Test.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using WebClient = Jinaga.Http.WebClient;

namespace Jinaga.Test.Http;

/// <summary>
/// Verifies the request <see cref="HttpConnection.PutStream"/> puts on the wire for the object
/// of a content-bearing fact, and how it classifies the replicator's answer. The replicator's
/// side of this contract is jinaga/jinaga-server#282.
/// </summary>
public class ContentUploadTest
{
    private static readonly Uri ReplicatorUrl = new Uri("https://replicator.example.com/");

    private const string FactType = "Photos.Photo";

    /// <summary>
    /// A base-64 hash carries <c>/</c> and <c>+</c>, which is why the hash is percent-encoded
    /// rather than put in the path as it stands.
    /// </summary>
    private const string HashWithDelimiters = "uQ/Wt+HfLKQ=";

    private static readonly byte[] ObjectBytes = Encoding.UTF8.GetBytes("the bytes of a photograph");

    [Fact]
    public async Task UploadContent_PutsTheObjectUnderTheFactTypeAndTheEncodedHash()
    {
        var harness = GivenHarness(Always(HttpStatusCode.Created, "{\"code\":\"stored\"}"));

        await harness.WebClient.UploadContent(
            FactType, HashWithDelimiters, new MemoryStream(ObjectBytes), "image/jpeg", CancellationToken.None);

        harness.Handler.Requests.Should().Equal(
            $"PUT /content/{FactType}/uQ%2FWt%2BHfLKQ%3D");
    }

    [Fact]
    public async Task UploadContent_SendsTheStreamsBytesAsTheDeclaredMediaType()
    {
        var harness = GivenHarness(Always(HttpStatusCode.Created, "{\"code\":\"stored\"}"));

        await harness.WebClient.UploadContent(
            FactType, HashWithDelimiters, new MemoryStream(ObjectBytes), "image/webp", CancellationToken.None);

        harness.Bodies.Should().HaveCount(1);
        harness.Bodies[0].Should().Equal(ObjectBytes);
        harness.MediaTypes.Should().Equal("image/webp");
    }

    public static TheoryData<HttpStatusCode, string> StoredStatuses => new TheoryData<HttpStatusCode, string>
    {
        { HttpStatusCode.Created, "stored" },
        { HttpStatusCode.OK, "already_stored" }
    };

    [Theory]
    [MemberData(nameof(StoredStatuses))]
    public async Task UploadContent_Completes_WhenTheReplicatorHasTheObject(HttpStatusCode status, string code)
    {
        var harness = GivenHarness(Always(status, $"{{\"code\":\"{code}\"}}"));

        Func<Task> upload = () => harness.WebClient.UploadContent(
            FactType, HashWithDelimiters, new MemoryStream(ObjectBytes), "image/jpeg", CancellationToken.None);

        await upload.Should().NotThrowAsync();
    }

    public static TheoryData<HttpStatusCode, string> RefusalStatuses => new TheoryData<HttpStatusCode, string>
    {
        { HttpStatusCode.Forbidden, "forbidden" },
        { HttpStatusCode.NotFound, "fact_missing" },
        { HttpStatusCode.RequestEntityTooLarge, "too_large" },
        { (HttpStatusCode)422, "unprocessable" }
    };

    [Theory]
    [MemberData(nameof(RefusalStatuses))]
    public async Task UploadContent_ThrowsContentRefusedCarryingTheCode_WhenTheReplicatorRefuses(
        HttpStatusCode status, string code)
    {
        string body = $"{{\"code\":\"{code}\"}}";
        var harness = GivenHarness(Always(status, body));

        Func<Task> upload = () => harness.WebClient.UploadContent(
            FactType, HashWithDelimiters, new MemoryStream(ObjectBytes), "image/jpeg", CancellationToken.None);

        var thrown = await upload.Should().ThrowAsync<ContentRefusedException>();
        thrown.Which.Code.Should().Be(code);
        thrown.Which.StatusCode.Should().Be(status);
        thrown.Which.Body.Should().Be(body);
    }

    /// <summary>
    /// A 403 on a request for facts is a <see cref="ForbiddenException"/>, and a 404 whose body
    /// is <c>feed_not_found</c> is a <see cref="FeedNotFoundException"/>. A refused upload is
    /// neither of those, because the vocabulary it is refused in is its own.
    /// </summary>
    [Fact]
    public async Task UploadContent_DoesNotThrowTheExceptionsAFactRequestWouldYield()
    {
        var harness = GivenHarness(Always(HttpStatusCode.Forbidden, "{\"code\":\"forbidden\"}"));

        Func<Task> upload = () => harness.WebClient.UploadContent(
            FactType, HashWithDelimiters, new MemoryStream(ObjectBytes), "image/jpeg", CancellationToken.None);

        var thrown = await upload.Should().ThrowAsync<ContentRefusedException>();
        thrown.Which.Should().NotBeAssignableTo<ForbiddenException>();
    }

    [Fact]
    public async Task UploadContent_ThrowsContentRefusedWithNoCode_WhenTheBodyCarriesNone()
    {
        const string body = "the replicator is out of disk";
        var harness = GivenHarness(Always(HttpStatusCode.InternalServerError, body, "text/plain"));

        Func<Task> upload = () => harness.WebClient.UploadContent(
            FactType, HashWithDelimiters, new MemoryStream(ObjectBytes), "image/jpeg", CancellationToken.None);

        var thrown = await upload.Should().ThrowAsync<ContentRefusedException>();
        thrown.Which.Code.Should().BeEmpty();
        thrown.Which.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        thrown.Which.Body.Should().Be(body);
    }

    [Fact]
    public async Task UploadContent_SendsTheWholeObjectAgain_WhenTheCredentialWasStale()
    {
        bool alreadyRefused = false;
        var harness = GivenHarness((request, index) =>
        {
            if (!alreadyRefused)
            {
                alreadyRefused = true;
                return Response(HttpStatusCode.Unauthorized, "{\"code\":\"unauthenticated\"}");
            }
            return Response(HttpStatusCode.Created, "{\"code\":\"stored\"}");
        });

        await harness.WebClient.UploadContent(
            FactType, HashWithDelimiters, new MemoryStream(ObjectBytes), "image/jpeg", CancellationToken.None);

        harness.ReauthenticateCount.Should().Be(1);
        harness.Bodies.Should().HaveCount(2);
        harness.Bodies[1].Should().Equal(ObjectBytes);
    }

    /// <summary>
    /// A stream that cannot seek has nothing to rewind, so the request after re-authenticating
    /// would carry the empty remainder of a stream the first attempt read to the end. Putting
    /// that under the hash of the whole object is worse than failing, so it fails.
    /// </summary>
    [Fact]
    public async Task UploadContent_Throws_WhenAStreamThatCannotSeekHasToBeSentAgain()
    {
        var harness = GivenHarness(Always(HttpStatusCode.Unauthorized, "{\"code\":\"unauthenticated\"}"));

        Func<Task> upload = () => harness.WebClient.UploadContent(
            FactType, HashWithDelimiters, new ForwardOnlyStream(ObjectBytes), "image/jpeg", CancellationToken.None);

        await upload.Should().ThrowAsync<InvalidOperationException>();
        harness.Bodies.Should().HaveCount(1);
    }

    /// <summary>
    /// A refused connection is the failure <see cref="RetryConfiguration"/> exists for, so the
    /// attempt that connects has to carry the whole object. The caller's stream is still the
    /// only copy of it, so it has to be readable when the second attempt rewinds it.
    /// </summary>
    [Fact]
    public async Task UploadContent_SendsTheWholeObjectAgain_WhenTheConnectionWasRefused()
    {
        var harness = GivenHarness(
            (request, index) => index == 0
                ? throw new HttpRequestException(
                    "the connection was refused",
                    new SocketException((int)SocketError.ConnectionRefused))
                : Response(HttpStatusCode.Created, "{\"code\":\"stored\"}"),
            new RetryConfiguration { InitialDelay = TimeSpan.FromMilliseconds(1) });

        await harness.WebClient.UploadContent(
            FactType, HashWithDelimiters, new MemoryStream(ObjectBytes), "image/jpeg", CancellationToken.None);

        harness.Bodies.Should().HaveCount(2);
        harness.Bodies[1].Should().Equal(ObjectBytes);
    }

    /// <summary>
    /// The caller owns the stream it hands over. It opened the stream, it hashed the object
    /// through it before saving the fact, and it may read or dispose it afterwards on its own
    /// terms.
    /// </summary>
    [Fact]
    public async Task UploadContent_LeavesTheCallersStreamOpen_WhenTheReplicatorStoresTheObject()
    {
        var harness = GivenHarness(Always(HttpStatusCode.Created, "{\"code\":\"stored\"}"));
        var content = new MemoryStream(ObjectBytes);

        await harness.WebClient.UploadContent(
            FactType, HashWithDelimiters, content, "image/jpeg", CancellationToken.None);

        content.CanRead.Should().BeTrue();
    }

    /// <summary>
    /// A refusal is the case where the caller most needs the stream: it reports the object it
    /// could not store, or tries again against another replicator.
    /// </summary>
    [Fact]
    public async Task UploadContent_LeavesTheCallersStreamOpen_WhenTheReplicatorRefusesTheObject()
    {
        var harness = GivenHarness(Always(HttpStatusCode.Forbidden, "{\"code\":\"forbidden\"}"));
        var content = new MemoryStream(ObjectBytes);

        Func<Task> upload = () => harness.WebClient.UploadContent(
            FactType, HashWithDelimiters, content, "image/jpeg", CancellationToken.None);

        await upload.Should().ThrowAsync<ContentRefusedException>();
        content.CanRead.Should().BeTrue();
    }

    /// <summary>
    /// The request declares how many bytes it carries, counted from the position the stream held
    /// when the call began, so a replicator reading a streamed body knows where the object ends.
    /// Only the content that carries the stream can declare that, so this holds whatever content
    /// the connection sends the stream through.
    /// </summary>
    [Fact]
    public async Task UploadContent_DeclaresTheLengthFromThePositionTheStreamHeld()
    {
        var harness = GivenHarness(Always(HttpStatusCode.Created, "{\"code\":\"stored\"}"));
        var content = new MemoryStream(ObjectBytes) { Position = 4 };

        await harness.WebClient.UploadContent(
            FactType, HashWithDelimiters, content, "image/jpeg", CancellationToken.None);

        harness.ContentLengths.Should().Equal(new long?[] { ObjectBytes.Length - 4 });
        harness.Bodies[0].Should().Equal(ObjectBytes.Skip(4));
    }

    /// <summary>
    /// The caller's stream can be slow, such as one that is itself a download. Cancelling the
    /// upload has to stop a read that is still waiting for bytes, because the call does not
    /// return until that read ends.
    /// </summary>
    [Fact]
    public async Task UploadContent_StopsReadingTheCallersStream_WhenTheUploadIsCancelled()
    {
        var content = new StalledStream();
        using var cancellation = new CancellationTokenSource();
        var harness = GivenHarness(Always(HttpStatusCode.Created, "{\"code\":\"stored\"}"));

        // The handler reads the body where it stands, so the upload runs on another thread.
        var upload = Task.Run(() => harness.WebClient.UploadContent(
            FactType, HashWithDelimiters, content, "image/jpeg", cancellation.Token));
        try
        {
            await content.ReadStarted.WaitAsync(TimeSpan.FromSeconds(10));
            cancellation.Cancel();

            Func<Task> cancelled = () => upload.WaitAsync(TimeSpan.FromSeconds(10));
            await cancelled.Should().ThrowAsync<OperationCanceledException>();
        }
        finally
        {
            content.Release();
        }
    }

    private static Func<HttpRequestMessage, int, HttpResponseMessage> Always(
        HttpStatusCode status, string body, string contentType = "application/json") =>
        (request, index) => Response(status, body, contentType);

    private static HttpResponseMessage Response(
        HttpStatusCode status, string body, string contentType = "application/json") =>
        new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, contentType)
        };

    /// <param name="retryConfiguration">
    /// Retries are off unless a test asks for them, because a test that drives a refusal would
    /// otherwise wait out the backoff before it saw one.
    /// </param>
    private static Harness GivenHarness(
        Func<HttpRequestMessage, int, HttpResponseMessage> respond,
        RetryConfiguration? retryConfiguration = null)
    {
        var harness = new Harness();
        harness.Handler = new FakeHttpMessageHandler((request, index) =>
        {
            if (request.Content != null)
            {
                // The length is read before the body, because reading the body buffers it and
                // a buffered content declares the length of what it buffered.
                harness.ContentLengths.Add(request.Content.Headers.ContentLength);
                harness.MediaTypes.Add(request.Content.Headers.ContentType?.MediaType ?? "");
                harness.Bodies.Add(request.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult());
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
            retryConfiguration ?? new RetryConfiguration { Enabled = false });
        harness.WebClient = new WebClient(connection);
        return harness;
    }

    /// <summary>
    /// A stream whose read waits for bytes that do not come, until it is cancelled or released.
    /// </summary>
    private class StalledStream : MemoryStream
    {
        private readonly TaskCompletionSource readStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task ReadStarted => readStarted.Task;

        public void Release() => released.TrySetResult();

        public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            readStarted.TrySetResult();
            await released.Task.WaitAsync(cancellationToken);
        }
    }

    private sealed class Harness
    {
        public FakeHttpMessageHandler Handler { get; set; } = null!;
        public WebClient WebClient { get; set; } = null!;
        public int ReauthenticateCount { get; set; }
        public List<byte[]> Bodies { get; } = new List<byte[]>();
        public List<string> MediaTypes { get; } = new List<string>();
        public List<long?> ContentLengths { get; } = new List<long?>();
    }

    /// <summary>
    /// Reads like a network stream: it yields its bytes once and cannot seek back.
    /// </summary>
    private sealed class ForwardOnlyStream : Stream
    {
        private readonly MemoryStream inner;

        public ForwardOnlyStream(byte[] bytes)
        {
            inner = new MemoryStream(bytes);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override void Flush() => inner.Flush();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
