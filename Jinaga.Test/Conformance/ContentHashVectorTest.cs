using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Jinaga.Content;

namespace Jinaga.Test.Conformance;

/// <summary>
/// The content-hash vectors of jinaga-spec: an object's bytes, and the string every library
/// must compute from them.
///
/// <para>
/// A content-bearing fact names its object by this hash, and the replicator recomputes it
/// while it streams an upload in and refuses bytes whose hash does not match the field. So the
/// function is not this library's to choose: jinaga-spec's <c>Policy.hash</c> is abstract and
/// its theorems hold for every hash, and these vectors are the one place the concrete one is
/// stated. Every expectation here comes from the pinned vectors, and no hash is written into
/// this source.
/// </para>
/// </summary>
public class ContentHashVectorTest
{
    public static IEnumerable<object[]> Vectors => ContentHashVector.Names();

    /// <summary>
    /// The hash of every vector's object, read from a stream that hands over as much as it is
    /// asked for.
    /// </summary>
    [Theory]
    [MemberData(nameof(Vectors))]
    public async Task ThePortComputesTheHashOfEveryVector(string name)
    {
        var vector = ContentHashVector.Load(name);

        using var content = new MemoryStream(vector.Bytes.ToArray(), writable: false);
        var hash = await ContentHash.ComputeAsync(content);

        hash.Should().Be(vector.Hash);
    }

    /// <summary>
    /// The same hashes, read from a stream that hands over fewer bytes per <c>Read</c> than
    /// the chunk size, so that an object reaches the digest in pieces that do not line up with
    /// it. jinaga-spec requires the chunked result to equal the one-shot result, and
    /// <c>larger-than-chunk</c> is the vector that is long enough to need more than one read
    /// either way: an implementation that hashed only what the first read returned, or that
    /// reset the digest per read, agrees with the vector above and fails here.
    /// </summary>
    [Theory]
    [MemberData(nameof(Vectors))]
    public async Task ThePortComputesTheSameHashFromAStreamThatReadsShort(string name)
    {
        var vector = ContentHashVector.Load(name);

        using var content = new ShortReadStream(vector.Bytes.ToArray(), mostPerRead: 1000);
        var hash = await ContentHash.ComputeAsync(content);

        hash.Should().Be(vector.Hash);
    }

    /// <summary>
    /// A read-only stream over bytes already in hand that never returns more than
    /// <c>mostPerRead</c> of them at a time, however much it is asked for. A
    /// <see cref="MemoryStream"/> always fills the buffer, so it cannot show that the digest
    /// accumulates across reads.
    /// </summary>
    private sealed class ShortReadStream : Stream
    {
        private readonly byte[] bytes;
        private readonly int mostPerRead;
        private int position;

        public ShortReadStream(byte[] bytes, int mostPerRead)
        {
            this.bytes = bytes;
            this.mostPerRead = mostPerRead;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int available = bytes.Length - position;
            int taken = Math.Min(Math.Min(count, mostPerRead), available);
            Array.Copy(bytes, position, buffer, offset, taken);
            position += taken;
            return taken;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.FromResult(Read(buffer, offset, count));

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => bytes.Length;
        public override long Position
        {
            get => position;
            set => throw new NotSupportedException();
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
