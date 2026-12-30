using System;
using System.Collections.Immutable;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Jinaga.Content;
using Jinaga.Facts;

namespace Jinaga.Http
{
    public interface IHttpConnection
    {
        Task<TResponse> Get<TResponse>(string path);
        Task GetStream<T>(string path, Func<T, Task> onResponse, Action<Exception> onError, System.Threading.CancellationToken cancellationToken);
        Task PostJson<TRequest>(string path, TRequest request);
        Task PostGraph(string path, FactGraph graph);

        /// <summary>
        /// Posts the graph, calling <paramref name="beforeEachAttempt"/> before every attempt to
        /// send it, including a retry. The callback stops the post by throwing. By default it is
        /// called once, before the post.
        /// </summary>
        Task PostGraph(string path, FactGraph graph, Action beforeEachAttempt)
        {
            beforeEachAttempt();
            return PostGraph(path, graph);
        }

        /// <summary>
        /// Posts the request as JSON, calling <paramref name="beforeEachAttempt"/> before every
        /// attempt to send it, including a retry. The callback stops the post by throwing. By
        /// default it is called once, before the post.
        /// </summary>
        Task PostJson<TRequest>(string path, TRequest request, Action beforeEachAttempt)
        {
            beforeEachAttempt();
            return PostJson(path, request);
        }

        /// <summary>
        /// Puts the stream's bytes as the request body, as the given media type.
        /// </summary>
        /// <remarks>
        /// The stream is read as it is sent rather than buffered whole, so an object larger than
        /// memory can be stored. A re-authentication or a retry sends it again from the position
        /// it held when the call began, which a stream that cannot seek cannot do; such a stream
        /// stops the second attempt with an <see cref="InvalidOperationException"/> rather than
        /// sending a truncated body.
        ///
        /// The caller owns the stream and disposes it. An implementation leaves it open, because
        /// a retry has to read it again and the caller may read it after the call returns.
        ///
        /// A status outside the 2xx range throws a <see cref="ContentRefusedException"/> carrying
        /// the replicator's refusal code, rather than the exception a request for facts would
        /// yield: the codes a content request is refused with are their own vocabulary.
        ///
        /// The default implementation throws <see cref="NotSupportedException"/>, so that a
        /// connection written before content upload existed keeps satisfying this interface.
        /// </remarks>
        Task PutStream(string path, Stream content, string mediaType, CancellationToken cancellationToken)
            => throw new NotSupportedException($"This connection cannot put a stream to {path}.");

        /// <summary>
        /// Posts the string as the request body, and reads the response's bytes back as a stream
        /// carrying the media type the response declared.
        /// </summary>
        /// <remarks>
        /// The response body is read as the caller reads the stream rather than buffered whole,
        /// so an object larger than memory can be read. The stream holds the response open: the
        /// caller disposes it when it is done.
        ///
        /// A status outside the 2xx range throws a <see cref="ContentRefusedException"/> carrying
        /// the replicator's refusal code, as a content request's refusals are their own
        /// vocabulary.
        ///
        /// The default implementation throws <see cref="NotSupportedException"/>, so that a
        /// connection written before content read existed keeps satisfying this interface.
        /// </remarks>
        Task<ContentResult> PostStringExpectingStream(string path, string request, CancellationToken cancellationToken)
            => throw new NotSupportedException($"This connection cannot read a stream from {path}.");

        Task<FactGraph> PostLoad(string path, LoadRequest request);
        Task<TResponse> PostStringExpectingJson<TResponse>(string path, string request);
        Task<ImmutableList<string>> GetAcceptedContentTypes(string path);
    }
}