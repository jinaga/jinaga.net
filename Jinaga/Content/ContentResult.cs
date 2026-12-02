using System.IO;

namespace Jinaga.Content
{
    /// <summary>
    /// The object of a content-bearing fact, as the replicator served it.
    /// </summary>
    public class ContentResult
    {
        /// <summary>
        /// The media type of an object whose type nothing states: the fact's declaration names
        /// no media type field, or the response that served it declared no content type. The
        /// bytes are still the object; what they mean is simply not said.
        /// </summary>
        /// <remarks>
        /// One constant, because sending an object of unstated type and reporting one are the
        /// same claim about the same absence.
        /// </remarks>
        internal const string UnknownMediaType = "application/octet-stream";

        public ContentResult(Stream content, string mediaType)
        {
            Content = content;
            MediaType = mediaType;
        }

        /// <summary>
        /// The object's bytes.
        /// </summary>
        /// <remarks>
        /// The stream holds the response open, so dispose it when the object has been read.
        /// It cannot seek, and its bytes arrive as the replicator sends them rather than
        /// buffered whole, so an object larger than memory can be read.
        ///
        /// <para>
        /// The stream read back from <see cref="JinagaClient"/> hashes the bytes as they are
        /// read and compares the digest to the hash the fact names, throwing a
        /// <see cref="ContentHashMismatchException"/> from the read that reaches the end if the
        /// two differ. A caller that stops before the end has verified nothing.
        /// </para>
        /// </remarks>
        public Stream Content { get; }

        /// <summary>
        /// The media type the replicator served the object as, from the response's
        /// <c>Content-Type</c>.
        /// </summary>
        public string MediaType { get; }
    }
}
