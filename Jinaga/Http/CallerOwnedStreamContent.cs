using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Jinaga.Http
{
    /// <summary>
    /// Request content that reads a stream the caller owns, as the body of one request.
    /// </summary>
    /// <remarks>
    /// The framework's <see cref="System.Net.Http.StreamContent"/> owns the stream it is given
    /// and closes it when the content is disposed. Every request this connection sends is
    /// disposed when its attempt ends, so content that owned the stream would close it under the
    /// caller: an upload could not be sent again after a failed connection, and the caller could
    /// not read the object it had just handed over. This content reads the stream and leaves it
    /// open, which is the only ownership a connection can claim over a stream its caller opened.
    ///
    /// The bytes are copied as they are sent, so an object larger than memory is never buffered
    /// whole. A length the caller counted is declared as the request's <c>Content-Length</c>; a
    /// stream of unknown length is sent without one.
    /// </remarks>
    internal sealed class CallerOwnedStreamContent : HttpContent
    {
        private readonly Stream stream;
        private readonly long? length;
        private readonly CancellationToken cancellationToken;

        /// <param name="stream">The stream to read, which this content does not dispose.</param>
        /// <param name="length">
        /// How many bytes the body carries, where the caller can count them, which is what the
        /// request declares as its <c>Content-Length</c>. Null sends the body without one.
        /// </param>
        /// <param name="cancellationToken">
        /// The caller's token, which stops a read of the stream that is still waiting for bytes.
        /// The serialization overload that receives a token is not in the framework this library
        /// targets, so the content carries the token itself.
        /// </param>
        public CallerOwnedStreamContent(Stream stream, long? length, CancellationToken cancellationToken)
        {
            this.stream = stream;
            this.length = length;
            this.cancellationToken = cancellationToken;
        }

        protected override Task SerializeToStreamAsync(Stream destination, TransportContext context)
        {
            return stream.CopyToAsync(destination, cancellationToken);
        }

        protected override bool TryComputeLength(out long computedLength)
        {
            computedLength = length ?? -1;
            return length.HasValue;
        }
    }
}
