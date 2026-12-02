using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Jinaga.Content
{
    /// <summary>
    /// Hashes a stream's bytes as its reader reads them, and refuses the stream at its end if
    /// the digest is not the hash the fact names.
    /// </summary>
    /// <remarks>
    /// The check happens on the read that reaches the end, rather than after the object has been
    /// collected, so that nothing is buffered whole: a caller reading an object larger than
    /// memory still learns that the bytes it was handed are not the ones the fact refers to.
    ///
    /// <para>
    /// The read that reaches the end throws instead of returning 0, which is what makes the
    /// failure reach a caller that only looks at the stream. A caller that stops before the end
    /// never reaches that read, so it has verified nothing.
    /// </para>
    /// </remarks>
    internal sealed class VerifyingStream : Stream
    {
        private readonly Stream inner;
        private readonly string factType;
        private readonly string expectedHash;
        private readonly IncrementalHash hash;

        private bool digestComputed;
        private ContentHashMismatchException? mismatch;

        public VerifyingStream(Stream inner, string factType, string expectedHash)
        {
            this.inner = inner ?? throw new ArgumentNullException(nameof(inner));
            this.factType = factType;
            this.expectedHash = expectedHash;
            this.hash = ContentHash.Begin();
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

        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = inner.Read(buffer, offset, count);
            return Accumulate(buffer.AsSpan(offset, read), count, read);
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            int read = await inner.ReadAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
            return Accumulate(buffer.AsSpan(offset, read), count, read);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            return Accumulate(buffer.Span.Slice(0, read), buffer.Length, read);
        }

        /// <summary>
        /// Appends what was read to the digest, or checks the digest once the stream has ended.
        /// A read that asked for no bytes returns none without reaching the end, so only a read
        /// that asked for some and got none is the end of the stream.
        /// </summary>
        private int Accumulate(ReadOnlySpan<byte> read, int requested, int count)
        {
            if (requested == 0)
            {
                return 0;
            }

            if (count > 0)
            {
                hash.AppendData(read);
                return count;
            }

            Verify();
            return 0;
        }

        /// <summary>
        /// Compares the digest of everything read to the hash the fact names. The outcome is
        /// computed once and reported on every read after the end, so a reader that keeps
        /// reading does not see a refused stream turn into an accepted one.
        /// </summary>
        private void Verify()
        {
            if (!digestComputed)
            {
                digestComputed = true;
                string actualHash = ContentHash.Complete(hash);
                if (!string.Equals(actualHash, expectedHash, StringComparison.Ordinal))
                {
                    mismatch = new ContentHashMismatchException(factType, expectedHash, actualHash);
                }
            }

            if (mismatch != null)
            {
                throw mismatch;
            }
        }

        public override void Flush() => inner.Flush();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        /// <summary>
        /// Disposes the stream underneath, and the accumulator with it. Disposing verifies
        /// nothing: a caller that stopped early has read only part of the object, and the
        /// digest of a part says nothing about the whole.
        /// </summary>
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                hash.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
