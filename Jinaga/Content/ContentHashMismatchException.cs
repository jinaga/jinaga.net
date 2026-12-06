using System;

namespace Jinaga.Content
{
    /// <summary>
    /// The bytes served for a content-bearing fact do not hash to the hash the fact names, so
    /// they are not the object that fact refers to.
    /// </summary>
    /// <remarks>
    /// The fact's own hash field is the expectation. A replicator sends an <c>ETag</c> beside
    /// the bytes, but that is the server's claim about what it stored, and checking the bytes
    /// against it would prove only that the server is consistent with itself.
    /// </remarks>
    public class ContentHashMismatchException : Exception
    {
        public ContentHashMismatchException(string factType, string expectedHash, string actualHash)
            : base($"The object served for a {factType} fact hashes to {actualHash}, " +
                $"and the fact names {expectedHash}. These are not the bytes that fact refers to.")
        {
            FactType = factType;
            ExpectedHash = expectedHash;
            ActualHash = actualHash;
        }

        /// <summary>
        /// The type of the fact that names the object.
        /// </summary>
        public string FactType { get; }

        /// <summary>
        /// The content hash the fact's declared hash field holds.
        /// </summary>
        public string ExpectedHash { get; }

        /// <summary>
        /// The content hash of the bytes that were served.
        /// </summary>
        public string ActualHash { get; }
    }
}
