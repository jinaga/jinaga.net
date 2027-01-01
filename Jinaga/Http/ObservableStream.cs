using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jinaga.Http
{
    public class ObservableStream<TResponse>
    {
        /// <summary>
        /// Characters taken from the reader at a time. It bounds one read rather than one line:
        /// a read returns as soon as the stream has given the reader anything to decode, so a
        /// line arrives as soon as the server sends it whatever this is set to.
        /// </summary>
        private const int ReadBufferSize = 1024;

        private readonly HttpResponseMessage httpResponse;
        private readonly Stream stream;
        private readonly ILogger logger;
        private readonly CancellationToken cancellationToken;

        public ObservableStream(HttpResponseMessage httpResponse, Stream stream, ILoggerFactory loggerFactory, CancellationToken cancellationToken)
        {
            this.httpResponse = httpResponse;
            this.stream = stream;
            this.logger = loggerFactory.CreateLogger<ObservableStream<TResponse>>();
            this.cancellationToken = cancellationToken;
        }

        public async Task Start(Func<string, Task> onData, Action<Exception> onError)
        {
            using var reader = new StreamReader(stream);

            var buffer = new char[ReadBufferSize];
            // Characters of a line that the reads so far have not finished.
            var partialLine = new StringBuilder();
            // Set while the line feed of a "\r\n" pair has yet to be read, so that the pair ends
            // one line rather than two. The carriage return can be the last character of one
            // read and the line feed the first character of the next, so this outlives a read.
            bool afterCarriageReturn = false;
            var lines = new List<string>();

            logger.LogTrace("Stream opened.");
            while (true)
            {
                int count;
                try
                {
                    // The token goes to the read itself. A feed is silent between the lines the
                    // replicator sends, so a read that cannot see the token ends when the next
                    // line arrives, which on a quiet feed is the replicator's next heartbeat.
                    // The observer that cancelled the token has stopped, and nobody will receive
                    // what that read returns.
                    count = await reader.ReadAsync(new Memory<char>(buffer), cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // The client ended the read, which closes the stream the same way the
                    // IOException below does.
                    break;
                }
                catch (IOException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                lines.Clear();
                for (int index = 0; index < count; index++)
                {
                    char character = buffer[index];
                    if (afterCarriageReturn)
                    {
                        afterCarriageReturn = false;
                        if (character == '\n')
                        {
                            continue;
                        }
                    }
                    if (character == '\r')
                    {
                        afterCarriageReturn = true;
                    }
                    else if (character != '\n')
                    {
                        partialLine.Append(character);
                        continue;
                    }
                    lines.Add(partialLine.ToString());
                    partialLine.Clear();
                }
                if (count == 0 && partialLine.Length > 0)
                {
                    // The server closed the stream without terminating its last line.
                    lines.Add(partialLine.ToString());
                    partialLine.Clear();
                }

                bool stopped = false;
                foreach (var line in lines)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        stopped = true;
                        break;
                    }

                    if (string.IsNullOrWhiteSpace(line))
                    {
                        continue;
                    }

                    try
                    {
                        logger.LogTrace("Stream received data.");
                        await onData(line);
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "Stream failed processing data.");
                        onError(ex);
                        stopped = true;
                        break;
                    }
                }

                if (stopped || count == 0)
                {
                    break;
                }
            }
            if (cancellationToken.IsCancellationRequested)
            {
                logger.LogTrace("Stream closed by client.");
            }
            else
            {
                logger.LogTrace("Stream closed by server.");
            }
            try
            {
                httpResponse.Dispose();
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Stream failed to dispose.");
            }
        }
    }
}
