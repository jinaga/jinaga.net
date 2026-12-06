using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Jinaga.Http
{
    /// <summary>
    /// A response body read as a stream, which holds its response open until the reader is done
    /// with it.
    /// </summary>
    /// <remarks>
    /// The response is read with <see cref="HttpCompletionOption.ResponseHeadersRead"/>, so it is
    /// still arriving when it is handed over. Disposing the response would close the body under
    /// its reader, so ownership passes to this stream, and disposing it disposes the response.
    /// </remarks>
    internal sealed class ResponseStream : Stream
    {
        private readonly HttpResponseMessage response;
        private readonly Stream body;

        public ResponseStream(HttpResponseMessage response, Stream body)
        {
            this.response = response;
            this.body = body;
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

        public override int Read(byte[] buffer, int offset, int count) =>
            body.Read(buffer, offset, count);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            body.ReadAsync(buffer, offset, count, cancellationToken);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            body.ReadAsync(buffer, cancellationToken);

        public override void Flush() => body.Flush();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                body.Dispose();
                response.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
