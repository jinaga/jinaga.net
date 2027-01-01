#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Jinaga.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jinaga.Test.Http;

/// <summary>
/// Drives <see cref="ObservableStream{TResponse}"/> over a stream that behaves the way a
/// replicator's feed does: it hands out bytes a few at a time, and between lines it stays open
/// and silent for as long as the replicator has nothing to send.
///
/// A fake <c>INetwork</c> cannot show what these tests show. It is handed a token that is
/// already cancelled, so the stream it stands in for is never read at all. The defect these
/// tests cover lives in the read itself: the feed goes quiet, the observer stops, and the read
/// has to end on the token rather than on the next line to arrive.
/// </summary>
public class ObservableStreamTest
{
    /// <summary>
    /// How long a test waits for <see cref="ObservableStream{TResponse}.Start"/> to return. It
    /// is an order of magnitude above what the operation takes, and bounding it is what makes a
    /// regression red instead of a run that hangs.
    /// </summary>
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Cancelling_EndsTheReadWithoutWaitingForTheNextLine()
    {
        // Nothing to deliver, so the first read finds the feed open and silent, as a read
        // between two of the replicator's heartbeats does.
        var stream = new ScriptedStream(Array.Empty<byte>(), bytesPerRead: 1, endOfStreamWhenExhausted: false);
        var content = new DisposeTrackingContent();
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        using var cancellation = new CancellationTokenSource();
        var observableStream = new ObservableStream<string>(
            response, stream, NullLoggerFactory.Instance, cancellation.Token);

        var lines = new List<string>();
        var errors = new List<Exception>();
        var start = observableStream.Start(
            line =>
            {
                lines.Add(line);
                return Task.CompletedTask;
            },
            errors.Add);

        try
        {
            await stream.Silent;
            stream.TokenOfSilentRead.CanBeCanceled.Should()
                .BeTrue("the read has to be given the token that the observer's Stop cancels");

            cancellation.Cancel();

            var finished = await Task.WhenAny(start, Task.Delay(Bound));
            finished.Should().BeSameAs(start,
                "Start returns when the token is cancelled, rather than waiting for the feed's next line");
            await start;
        }
        finally
        {
            // Lets a read that the cancellation did not end finish, so a failure reports
            // itself instead of leaving a task pending for the rest of the run.
            stream.Abandon();
        }

        lines.Should().BeEmpty("cancelling delivers no data");
        errors.Should().BeEmpty("cancelling is not an error, so Subscriber does not reconnect");
        content.Disposed.Should().BeTrue("the response is disposed once the stream ends");
    }

    [Fact]
    public async Task DeliversALineWholeWhenItIsSplitAcrossReads()
    {
        // One byte per read splits every line, and splits the two bytes of 'é' between two
        // reads as well. The blank first line, the bare line feed, and the unterminated last
        // line each exercise a branch of the line splitting.
        var payload = "\r\n{\"é\":1}\r\n\n{\"b\":2}\r\n{\"c\":3}";
        var stream = new ScriptedStream(
            Encoding.UTF8.GetBytes(payload), bytesPerRead: 1, endOfStreamWhenExhausted: true);
        var content = new DisposeTrackingContent();
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        using var cancellation = new CancellationTokenSource();
        var observableStream = new ObservableStream<string>(
            response, stream, NullLoggerFactory.Instance, cancellation.Token);

        var lines = new List<string>();
        var errors = new List<Exception>();
        var start = observableStream.Start(
            line =>
            {
                lines.Add(line);
                return Task.CompletedTask;
            },
            errors.Add);

        var finished = await Task.WhenAny(start, Task.Delay(Bound));
        finished.Should().BeSameAs(start, "Start returns when the server closes the stream");
        await start;

        lines.Should().Equal("{\"é\":1}", "{\"b\":2}", "{\"c\":3}");
        errors.Should().BeEmpty();
    }

    /// <summary>
    /// A stream that hands out its content a few bytes at a time, and then either ends or stays
    /// open and silent. A silent read records the token it was given and ends only when that
    /// token is cancelled, which is what a socket read does.
    /// </summary>
    private sealed class ScriptedStream : Stream
    {
        private readonly byte[] content;
        private readonly int bytesPerRead;
        private readonly bool endOfStreamWhenExhausted;
        private readonly TaskCompletionSource<bool> silent =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<int> quiet =
            new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        private int position;

        public ScriptedStream(byte[] content, int bytesPerRead, bool endOfStreamWhenExhausted)
        {
            this.content = content;
            this.bytesPerRead = bytesPerRead;
            this.endOfStreamWhenExhausted = endOfStreamWhenExhausted;
        }

        /// <summary>Completes once the content has run out and a read is waiting on a silent stream.</summary>
        public Task Silent => silent.Task;

        /// <summary>The token the silent read was given.</summary>
        public CancellationToken TokenOfSilentRead { get; private set; }

        /// <summary>Ends a silent read as though the server had closed the stream.</summary>
        public void Abandon() => quiet.TrySetResult(0);

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (position < content.Length)
            {
                int length = Math.Min(Math.Min(bytesPerRead, count), content.Length - position);
                Array.Copy(content, position, buffer, offset, length);
                position += length;
                return length;
            }

            if (endOfStreamWhenExhausted)
            {
                return 0;
            }

            TokenOfSilentRead = cancellationToken;
            silent.TrySetResult(true);
            using (cancellationToken.Register(() => quiet.TrySetCanceled(cancellationToken)))
            {
                return await quiet.Task;
            }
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

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException("This stream is read asynchronously.");

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>
    /// Content that records its own disposal. Disposing an <see cref="HttpResponseMessage"/>
    /// disposes the content it carries, so this is how the test reads whether the stream
    /// disposed the response.
    /// </summary>
    private sealed class DisposeTrackingContent : HttpContent
    {
        public bool Disposed { get; private set; }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            Task.CompletedTask;

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}
