using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Jinaga.Content
{
    /// <summary>
    /// The content hash of an object: the base64 of the SHA-512 digest of its raw bytes.
    /// </summary>
    /// <remarks>
    /// A content-bearing fact names its object by this hash, and the replicator recomputes it
    /// while it streams an upload in and refuses bytes whose hash does not match the field. So
    /// a client has to compute the same string the replicator does, and jinaga-spec's
    /// <c>content-hash</c> vectors are what fix it: the standard base64 encoding (RFC 4648 §4,
    /// with <c>=</c> padding) of the SHA-512 digest of the bytes as they are.
    ///
    /// <para>
    /// That is the digest and the encoding a fact hash uses
    /// (<c>Jinaga.Identity.IdentityUtilities</c>), applied to raw bytes rather than to a
    /// canonical string: no serialization, no UTF-8 decoding or encoding, and no prefix. A
    /// byte sequence that is not valid UTF-8 therefore hashes to the digest of those bytes,
    /// where decoding it to a string first would substitute U+FFFD and give another hash.
    /// </para>
    /// </remarks>
    public static class ContentHash
    {
        /// <summary>
        /// The number of bytes read from the stream at a time. The digest is accumulated
        /// chunk by chunk, so an object of any size is hashed without being buffered whole,
        /// and chunking cannot change the result: hashing the bytes in chunks of any size, in
        /// order, gives the one-shot digest.
        /// </summary>
        private const int ChunkSize = 64 * 1024;

        /// <summary>
        /// Computes the content hash of a stream of object bytes, reading it to the end.
        /// </summary>
        /// <param name="content">
        /// The object's bytes. Read from the current position to the end, in chunks; the
        /// stream is neither buffered whole nor disposed.
        /// </param>
        /// <param name="cancellationToken">Cancels the read.</param>
        /// <returns>
        /// The base64 of the SHA-512 digest of the bytes read, which is the value a
        /// content-bearing fact's hash field holds.
        /// </returns>
        public static async Task<string> ComputeAsync(Stream content, CancellationToken cancellationToken = default)
        {
            if (content == null)
            {
                throw new ArgumentNullException(nameof(content));
            }

            using var hash = Begin();
            var buffer = new byte[ChunkSize];
            int count;
            while ((count = await content.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false)) > 0)
            {
                hash.AppendData(buffer, 0, count);
            }
            return Complete(hash);
        }

        /// <summary>
        /// Starts accumulating a content hash, for bytes that arrive a chunk at a time rather
        /// than from a stream this class reads itself.
        /// </summary>
        /// <remarks>
        /// This and <see cref="Complete"/> are where the digest and the encoding are named, so
        /// that a caller which interleaves hashing with its own reads computes the same string
        /// <see cref="ComputeAsync"/> does rather than restating the algorithm.
        /// </remarks>
        internal static IncrementalHash Begin()
        {
            return IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        }

        /// <summary>
        /// The content hash of everything appended to the accumulator, which it resets.
        /// </summary>
        internal static string Complete(IncrementalHash hash)
        {
            return Convert.ToBase64String(hash.GetHashAndReset());
        }
    }
}
