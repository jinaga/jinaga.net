using Jinaga.Content;
using Jinaga.Facts;
using Jinaga.Projections;
using System;
using System.Collections.Immutable;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Jinaga.Services
{
    public interface INetwork
    {
        delegate void AuthenticationStateChanged(JinagaAuthenticationState state);
        event AuthenticationStateChanged? OnAuthenticationStateChanged;

        Task<(FactGraph graph, UserProfile profile)> Login(CancellationToken cancellationToken);

        /// <summary>
        /// Declares a specification to the replicator and reads back the feeds it resolves to.
        /// </summary>
        /// <remarks>
        /// The decisions are the replicator's own, one per feed it considered, and they carry
        /// the distinctions the feed list cannot: a feed the distribution policy denied is not
        /// a feed with no facts. An implementation that answers from its own store rather than
        /// from a replicator reports every feed it returns as
        /// <see cref="DistributionDecision.Authorized"/>.
        /// </remarks>
        /// <param name="givenTuple">The starting points of the specification</param>
        /// <param name="specification">The specification to declare</param>
        /// <param name="cancellationToken">To cancel the operation</param>
        /// <returns>The feeds to fetch, and what the replicator decided about each one it considered</returns>
        Task<(ImmutableList<string> feeds, ImmutableList<FeedDecision> decisions)> Feeds(FactReferenceTuple givenTuple, Specification specification, CancellationToken cancellationToken);
        Task<(ImmutableList<Facts.FactReference> references, string bookmark)> FetchFeed(string feed, string bookmark, CancellationToken cancellationToken);
        void StreamFeed(string feed, string bookmark, CancellationToken cancellationToken, Func<ImmutableList<FactReference>, string, Task> onResponse, Action<Exception> onError);
        Task<FactGraph> Load(ImmutableList<FactReference> factReferences, CancellationToken cancellationToken);
        Task Save(FactGraph graph, CancellationToken cancellationToken);

        /// <summary>
        /// Uploads the facts under the given user.
        ///
        /// The client chose these facts because <paramref name="uploader"/> was logged in.
        /// An implementation that can tell who is logged in checks, before every attempt to
        /// send, including a retry, that the same user still is, and sends nothing if not.
        /// By default it sends the graph without checking.
        /// </summary>
        /// <param name="graph">The facts to upload, with their ancestors</param>
        /// <param name="uploader">Public key of the user the facts are sent under, or null if the client cannot tell</param>
        /// <param name="cancellationToken">To cancel the operation</param>
        Task Save(FactGraph graph, string? uploader, CancellationToken cancellationToken)
            => Save(graph, cancellationToken);

        /// <summary>
        /// Puts the object of a content-bearing fact, which the replicator stores under the
        /// fact's type and hash.
        /// </summary>
        /// <remarks>
        /// The caller has already sent the fact, because a replicator stores an object only
        /// beside the fact that names it.
        ///
        /// The default implementation throws <see cref="NotSupportedException"/>. A network that
        /// answers from its own store has nowhere to put an object, and so does a client
        /// configured with no replicator endpoint.
        /// </remarks>
        /// <param name="factType">The type of the fact the object belongs to</param>
        /// <param name="hash">The hash of that fact, unencoded</param>
        /// <param name="content">
        /// The object's bytes, read as they are sent. The caller owns this stream and disposes
        /// it; an implementation leaves it open.
        /// </param>
        /// <param name="mediaType">The media type to send the object as</param>
        /// <param name="cancellationToken">To cancel the operation</param>
        Task UploadContent(string factType, string hash, Stream content, string mediaType, CancellationToken cancellationToken)
            => throw new NotSupportedException(
                $"This client has no replicator to store the object of a {factType} fact. Set JinagaClientOptions.HttpEndpoint to upload content.");

        /// <summary>
        /// Reads the object of a content-bearing fact, proving access to it with a
        /// specification.
        /// </summary>
        /// <remarks>
        /// The replicator serves the object only when the distribution rules share that
        /// specification's results with the caller and those results include the fact. The
        /// specification is therefore passed as it is, rather than already rendered: an
        /// implementation renders it the one way it declares a feed, so a read proves access
        /// in the same text a feed is registered with.
        ///
        /// Nothing here checks that the bytes are the object the fact names. The caller holds
        /// the fact, and so holds the hash the bytes are checked against.
        ///
        /// The default implementation throws <see cref="NotSupportedException"/>. A network
        /// that answers from its own store has no object to serve, and so does a client
        /// configured with no replicator endpoint.
        /// </remarks>
        /// <param name="factType">The type of the fact the object belongs to</param>
        /// <param name="hash">The hash of that fact, unencoded</param>
        /// <param name="givenTuple">The starting points of the proof</param>
        /// <param name="proof">The specification whose results have to include the fact</param>
        /// <param name="cancellationToken">To cancel the operation</param>
        /// <returns>The object's bytes, as they arrive, and the media type they were served as</returns>
        Task<ContentResult> ReadContent(string factType, string hash, FactReferenceTuple givenTuple, Specification proof, CancellationToken cancellationToken)
            => throw new NotSupportedException(
                $"This client has no replicator to read the object of a {factType} fact. Set JinagaClientOptions.HttpEndpoint to read content.");
    }
}
