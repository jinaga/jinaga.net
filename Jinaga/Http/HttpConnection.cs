using System;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jinaga.Content;
using Jinaga.Facts;
using Microsoft.Extensions.Logging;

namespace Jinaga.Http
{
    public class HttpConnection : IHttpConnection
    {
        private const string JsonContentType = "application/json";
        private const string JinagaGraphContentType = "application/x-jinaga-graph-v1";
        private const string JinagaFeedStreamContentType = "application/x-jinaga-feed-stream";

        /// <summary>
        /// 419 is not a member of <see cref="HttpStatusCode"/>. Deployments use it to signal an
        /// expired token, and jinaga.js re-authenticates on it (src/http/fetch.ts).
        /// </summary>
        private const HttpStatusCode PageExpired = (HttpStatusCode)419;

        private readonly HttpClient httpClient;
        private readonly ILoggerFactory loggerFactory;
        private readonly Action<HttpRequestHeaders> setRequestHeaders;
        private readonly Func<Task<JinagaAuthenticationState>> reauthenticate;
        private readonly Action<JinagaAuthenticationState> setAuthenticationState;
        private readonly RetryConfiguration retryConfiguration;
        private readonly ILogger logger;

        public HttpConnection(Uri baseUrl, ILoggerFactory loggerFactory, Action<HttpRequestHeaders> setRequestHeaders, Func<Task<JinagaAuthenticationState>> reauthenticate, Action<JinagaAuthenticationState> setAuthenticationState, RetryConfiguration retryConfiguration)
            : this(new HttpClient(), baseUrl, loggerFactory, setRequestHeaders, reauthenticate, setAuthenticationState, retryConfiguration)
        {
        }

        /// <summary>
        /// Sends requests through the given message handler rather than the network.
        /// This is the seam that lets a test drive the status-code behavior of this class.
        /// </summary>
        internal HttpConnection(HttpMessageHandler messageHandler, Uri baseUrl, ILoggerFactory loggerFactory, Action<HttpRequestHeaders> setRequestHeaders, Func<Task<JinagaAuthenticationState>> reauthenticate, Action<JinagaAuthenticationState> setAuthenticationState, RetryConfiguration retryConfiguration)
            : this(new HttpClient(messageHandler), baseUrl, loggerFactory, setRequestHeaders, reauthenticate, setAuthenticationState, retryConfiguration)
        {
        }

        private HttpConnection(HttpClient httpClient, Uri baseUrl, ILoggerFactory loggerFactory, Action<HttpRequestHeaders> setRequestHeaders, Func<Task<JinagaAuthenticationState>> reauthenticate, Action<JinagaAuthenticationState> setAuthenticationState, RetryConfiguration retryConfiguration)
        {
            this.httpClient = httpClient;
            this.logger = loggerFactory.CreateLogger<HttpConnection>();
            this.retryConfiguration = retryConfiguration;

            if (!baseUrl.AbsoluteUri.EndsWith("/"))
            {
                baseUrl = new Uri(baseUrl.AbsoluteUri + "/");
            }
            httpClient.BaseAddress = baseUrl;
            this.loggerFactory = loggerFactory;
            this.setRequestHeaders = setRequestHeaders;
            this.reauthenticate = reauthenticate;
            this.setAuthenticationState = setAuthenticationState;
        }

        public Task<TResponse> Get<TResponse>(string path)
        {
            return WithHttpClient(() => {
                var httpRequestMessage = new HttpRequestMessage(HttpMethod.Get, path);
                httpRequestMessage.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(JsonContentType));
                return httpRequestMessage;
            },
                async httpResponse =>
                {
                    string body = await httpResponse.Content.ReadAsStringAsync().ConfigureAwait(false);
                    var response = MessageSerializer.Deserialize<TResponse>(body);
                    return response;
                });
        }

        public async Task GetStream<T>(string path, Func<T, Task> onResponse, Action<Exception> onError, CancellationToken cancellationToken)
        {
            var observableStream = await GetObservableStream<T>(path, JinagaFeedStreamContentType, cancellationToken).ConfigureAwait(false);
            await observableStream.Start(async line =>
            {
                T response = MessageSerializer.Deserialize<T>(line.TrimEnd('\r', '\n'));
                await onResponse(response);
            }, onError);
        }

        private Task<ObservableStream<TResponse>> GetObservableStream<TResponse>(string path, string contentType, CancellationToken cancellationToken)
        {
            return WithHttpClientStreaming(() =>
            {
                var request = new HttpRequestMessage(HttpMethod.Get, path);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(contentType));
                return request;
            }, async httpResponse =>
            {
                var stream = await httpResponse.Content.ReadAsStreamAsync().ConfigureAwait(false);
                return new ObservableStream<TResponse>(httpResponse, stream, loggerFactory, cancellationToken);
            });
        }

        public Task PostJson<TRequest>(string path, TRequest request)
        {
            return PostJson(path, request, () => { });
        }

        /// <summary>
        /// Posts the request as JSON, calling <paramref name="beforeEachAttempt"/> before every
        /// attempt to send it: the first, each retry after a connection failure, and the one
        /// after re-authenticating. The callback stops the post by throwing.
        /// </summary>
        public Task PostJson<TRequest>(string path, TRequest request, Action beforeEachAttempt)
        {
            return WithHttpClient(() =>
                {
                    var httpRequest = new HttpRequestMessage(HttpMethod.Post, path);
                    string body = MessageSerializer.Serialize(request);
                    httpRequest.Content = new StringContent(body, Encoding.UTF8, JsonContentType);
                    httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(JsonContentType));
                    return httpRequest;
                },
                httpResponse => Task.FromResult(true),
                beforeEachAttempt);
        }

        public Task PostGraph(string path, FactGraph graph)
        {
            return PostGraph(path, graph, () => { });
        }

        /// <summary>
        /// Posts the graph, calling <paramref name="beforeEachAttempt"/> before every attempt
        /// to send it: the first, each retry after a connection failure, and the one after
        /// re-authenticating. The callback stops the post by throwing.
        /// </summary>
        public Task PostGraph(string path, FactGraph graph, Action beforeEachAttempt)
        {
            return WithHttpClient(() =>
            {
                var httpRequest = new HttpRequestMessage(HttpMethod.Post, path);

                var content = new StreamContent(stream =>
                {
                    using var graphSerializer = new GraphSerializer(stream);
                    graphSerializer.Serialize(graph);
                });

                content.Headers.ContentType = new MediaTypeHeaderValue(JinagaGraphContentType);
                httpRequest.Content = content;

                return httpRequest;
            },
            httpResponse => Task.FromResult(true),
            beforeEachAttempt);
        }

        /// <summary>
        /// Puts the stream's bytes as the request body, through the same retry and
        /// re-authentication path every other request takes.
        /// </summary>
        /// <remarks>
        /// Each attempt wraps the stream in fresh content and rewinds it to the position it held
        /// when the call began, because the first attempt has read it to the end. A stream that
        /// cannot seek has nothing to rewind, so a second attempt stops rather than putting a
        /// truncated body under the hash of the whole object.
        ///
        /// The caller owns the stream and disposes it. This leaves it open, so that the attempt
        /// after a failed connection has an object to send and the caller can read what it
        /// handed over.
        /// </remarks>
        public Task PutStream(string path, Stream content, string mediaType, CancellationToken cancellationToken)
        {
            long? start = content.CanSeek ? content.Position : (long?)null;
            int attempts = 0;
            return WithHttpClient(() =>
                {
                    if (attempts++ > 0)
                    {
                        if (start == null)
                        {
                            throw new InvalidOperationException(
                                $"The object at {path} has to be sent again, and the stream cannot seek back to where it started.");
                        }
                        content.Position = start.Value;
                    }

                    var httpRequest = new HttpRequestMessage(HttpMethod.Put, path);
                    // This content reads the stream as it sends it, so an object larger than
                    // memory is never buffered whole, and leaves it open, because the request is
                    // disposed when its attempt ends and the stream is the caller's.
                    var body = new CallerOwnedStreamContent(content, start.HasValue ? content.Length - start.Value : (long?)null, cancellationToken);
                    body.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
                    httpRequest.Content = body;
                    return httpRequest;
                },
                httpResponse => Task.FromResult(true),
                classifyError: (statusCode, responseBody, _) => ContentRefusedException.ForResponse(statusCode, responseBody),
                cancellationToken: cancellationToken);
        }

        /// <summary>
        /// Posts the string as the request body and hands back the response body as a stream,
        /// which holds the response open until it is disposed.
        /// </summary>
        /// <remarks>
        /// The body is streamed rather than buffered, so the object does not have to fit in
        /// memory. Nothing here verifies what arrives: the caller that knows which hash the
        /// bytes should have is the one that checks them.
        /// </remarks>
        public Task<ContentResult> PostStringExpectingStream(string path, string request, CancellationToken cancellationToken)
        {
            return WithHttpClientStreaming(() =>
            {
                var httpRequest = new HttpRequestMessage(HttpMethod.Post, path);
                httpRequest.Content = new StringContent(request);
                return httpRequest;
            },
            async httpResponse =>
            {
                var body = await httpResponse.Content.ReadAsStreamAsync().ConfigureAwait(false);
                string mediaType = httpResponse.Content.Headers.ContentType?.MediaType ?? ContentResult.UnknownMediaType;
                return new ContentResult(new ResponseStream(httpResponse, body), mediaType);
            },
            classifyError: (statusCode, responseBody, _) => ContentRefusedException.ForResponse(statusCode, responseBody),
            cancellationToken: cancellationToken);
        }

        public Task<FactGraph> PostLoad(string path, LoadRequest request)
        {
            return WithHttpClient(() =>
                {
                    var httpRequest = new HttpRequestMessage(HttpMethod.Post, path);
                    string json = MessageSerializer.Serialize(request);
                    httpRequest.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(json));
                    httpRequest.Content.Headers.ContentType = new MediaTypeHeaderValue(JsonContentType);
                    httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(JinagaGraphContentType));
                    httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(JsonContentType));
                    return httpRequest;
                },
                async httpResponse =>
                {
                    // If the content type is application/x-jinaga-graph-v1, then deserialize the response as a graph.
                    // Otherwise, deserialize it as JSON.
                    if (httpResponse.Content.Headers.ContentType.MediaType == JinagaGraphContentType)
                    {
                        var graphDeserializer = new GraphDeserializer();
                        using var stream = await httpResponse.Content.ReadAsStreamAsync().ConfigureAwait(false);
                        graphDeserializer.Deserialize(stream);
                        return graphDeserializer.Graph;
                    }
                    else
                    {
                        string body = await httpResponse.Content.ReadAsStringAsync().ConfigureAwait(false);
                        var response = MessageSerializer.Deserialize<LoadResponse>(body);
                        var builder = new FactGraphBuilder();
                        foreach (var factRecord in response.Facts)
                        {
                            var fact = FactReader.ReadFact(factRecord);
                            builder.Add(new FactEnvelope(fact, ImmutableList<FactSignature>.Empty));
                        }

                        FactGraph graph = builder.Build();
                        return graph;
                    }
                });
        }

        public Task<TResponse> PostStringExpectingJson<TResponse>(string path, string request)
        {
            return WithHttpClient(() =>
            {
                var httpRequest = new HttpRequestMessage(HttpMethod.Post, path);
                httpRequest.Content = new StringContent(request);
                httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(JsonContentType));
                return httpRequest;
            },
            async httpResponse =>
            {
                string body = await httpResponse.Content.ReadAsStringAsync().ConfigureAwait(false);
                var response = MessageSerializer.Deserialize<TResponse>(body);
                return response;
            });
        }

        public async Task<ImmutableList<string>> GetAcceptedContentTypes(string path)
        {
            return await ExecuteWithRetry(async () =>
            {
                var stopwatch = Stopwatch.StartNew();
                using var request = new HttpRequestMessage(HttpMethod.Options, path);
                logger.LogTrace("HTTP {method} {baseAddress}{path}", request.Method, httpClient.BaseAddress, request.RequestUri);
                using var response = await httpClient.SendAsync(request).ConfigureAwait(false);
                await CheckForError(response, stopwatch, request.RequestUri).ConfigureAwait(false);
                var acceptedContentTypes = response.Headers
                    .Where(h => h.Key.ToLowerInvariant() == "accept-post")
                    .SelectMany(h => h.Value)
                    .SelectMany(v => v.Split(','))
                    .Select(v => v.Trim())
                    .ToImmutableList();
                return acceptedContentTypes;
            }).ConfigureAwait(false);
        }

        private async Task<T> ExecuteWithRetry<T>(
            Func<Task<T>> operation,
            CancellationToken cancellationToken = default)
        {
            if (!retryConfiguration.Enabled)
            {
                return await operation().ConfigureAwait(false);
            }

            var delay = retryConfiguration.InitialDelay;
            var stopwatch = Stopwatch.StartNew();
            var attempts = 0;

            while (true)
            {
                try
                {
                    return await operation().ConfigureAwait(false);
                }
                catch (HttpRequestException ex) when (
                    (ex.InnerException is System.Net.Sockets.SocketException socketEx &&
                    (socketEx.SocketErrorCode == System.Net.Sockets.SocketError.ConnectionRefused ||
                     socketEx.SocketErrorCode == System.Net.Sockets.SocketError.ConnectionReset ||
                     socketEx.SocketErrorCode == System.Net.Sockets.SocketError.TimedOut)) ||
                    ex.Message.Contains("No connection could be made because the target machine actively refused it"))
                {
                    attempts++;
                    if (stopwatch.Elapsed > retryConfiguration.Timeout)
                    {
                        logger.LogError(ex, "Connection failed after {elapsed:g} and {attempts} attempts", stopwatch.Elapsed, attempts);
                        throw;
                    }

                    logger.LogWarning("Connection attempt {attempts} failed, retrying in {delay:g}", attempts, delay);
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                    
                    delay = TimeSpan.FromTicks(Math.Min(
                        (long)(delay.Ticks * retryConfiguration.BackoffMultiplier),
                        retryConfiguration.MaxDelay.Ticks
                    ));
                }
            }
        }

        /// <param name="beforeEachAttempt">
        /// Called before every request is sent, including each retry and the request after
        /// re-authenticating. It stops the operation by throwing, before anything is sent.
        /// </param>
        /// <param name="classifyError">
        /// Chooses the exception a status outside the 2xx range throws. By default that is
        /// <see cref="JinagaHttpException.ForResponse"/>, which classifies the responses to a
        /// request for facts. An endpoint whose refusals carry their own vocabulary passes its
        /// own, so one classification governs each endpoint and no caller matches on a status.
        /// </param>
        private async Task<T> WithHttpClient<T>(
            Func<HttpRequestMessage> createRequest,
            Func<HttpResponseMessage, Task<T>> processResponse,
            Action? beforeEachAttempt = null,
            Func<HttpStatusCode, string, Uri?, JinagaHttpException>? classifyError = null,
            CancellationToken cancellationToken = default)
        {
            return await ExecuteWithRetry(async () =>
            {
                var stopwatch = Stopwatch.StartNew();
                using var request = createRequest();
                logger.LogTrace("HTTP {method} {baseAddress}{path}", request.Method, httpClient.BaseAddress, request.RequestUri);
                beforeEachAttempt?.Invoke();
                setRequestHeaders(request.Headers);
                using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (CredentialIsStale(response.StatusCode))
                {
                    logger.LogTrace("HTTP response {statusCode}: Re-authenticating", response.StatusCode);
                    var authenticationState = await reauthenticate().ConfigureAwait(false);
                    setAuthenticationState(authenticationState);
                    if (authenticationState == JinagaAuthenticationState.Authenticated)
                    {
                        using var retryRequest = createRequest();
                        beforeEachAttempt?.Invoke();
                        setRequestHeaders(retryRequest.Headers);
                        using var retryResponse = await httpClient.SendAsync(retryRequest, cancellationToken).ConfigureAwait(false);
                        await CheckForError(retryResponse, stopwatch, retryRequest.RequestUri, classifyError).ConfigureAwait(false);
                        var retryResult = await processResponse(retryResponse).ConfigureAwait(false);
                        return retryResult;
                    }
                    else
                    {
                        throw new UnauthorizedAccessException();
                    }
                }
                else
                {
                    await CheckForError(response, stopwatch, request.RequestUri, classifyError).ConfigureAwait(false);
                    var result = await processResponse(response).ConfigureAwait(false);
                    return result;
                }
            }, cancellationToken).ConfigureAwait(false);
        }

        /// <param name="classifyError">
        /// Chooses the exception a status outside the 2xx range throws, as in
        /// <see cref="WithHttpClient{T}"/>. By default that is
        /// <see cref="JinagaHttpException.ForResponse"/>.
        /// </param>
        private async Task<T> WithHttpClientStreaming<T>(
            Func<HttpRequestMessage> createRequest,
            Func<HttpResponseMessage, Task<T>> processResponse,
            Func<HttpStatusCode, string, Uri?, JinagaHttpException>? classifyError = null,
            CancellationToken cancellationToken = default)
        {
            return await ExecuteWithRetry(async () =>
            {
                var stopwatch = Stopwatch.StartNew();
                using var request = createRequest();
                logger.LogTrace("HTTP {method} stream {baseAddress}{path}", request.Method, httpClient.BaseAddress, request.RequestUri);
                setRequestHeaders(request.Headers);
                HttpResponseMessage? response = null;
                try
                {
                    response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                    if (CredentialIsStale(response.StatusCode))
                    {
                        logger.LogTrace("HTTP response {statusCode}: Re-authenticating", response.StatusCode);
                        var authenticationState = await reauthenticate().ConfigureAwait(false);
                        setAuthenticationState(authenticationState);
                        if (authenticationState == JinagaAuthenticationState.Authenticated)
                        {
                            using var retryRequest = createRequest();
                            setRequestHeaders(retryRequest.Headers);
                            response.Dispose();
                            response = await httpClient.SendAsync(retryRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                            await CheckForError(response, stopwatch, retryRequest.RequestUri, classifyError).ConfigureAwait(false);
                            var retryResult = await processResponse(response).ConfigureAwait(false);
                            // We've transferred ownership of the response to the stream we return.
                            response = null;
                            return retryResult;
                        }
                        else
                        {
                            throw new UnauthorizedAccessException();
                        }
                    }
                    else
                    {
                        await CheckForError(response, stopwatch, request.RequestUri, classifyError).ConfigureAwait(false);
                        var result = await processResponse(response).ConfigureAwait(false);
                        // We've transferred ownership of the response to the stream we return.
                        response = null;
                        return result;
                    }
                }
                finally
                {
                    if (response != null)
                    {
                        response.Dispose();
                    }
                }
            }, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// The set of statuses with which a replicator reports that the credential presented is
        /// stale, stated once for both of the sites that re-authenticate.
        /// </summary>
        private static bool CredentialIsStale(HttpStatusCode statusCode)
        {
            return statusCode == HttpStatusCode.Unauthorized ||
                statusCode == HttpStatusCode.ProxyAuthenticationRequired ||
                statusCode == PageExpired;
        }

        private async Task CheckForError(
            HttpResponseMessage response,
            Stopwatch stopwatch,
            Uri? requestUri,
            Func<HttpStatusCode, string, Uri?, JinagaHttpException>? classifyError = null)
        {
            if (!response.IsSuccessStatusCode)
            {
                string body = string.Empty;
                try
                {
                    // Read the content of the error from the response.
                    body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    logger.LogError("HTTP error {statusCode} after {elapsedMilliseconds} ms: {body}", response.StatusCode, stopwatch.ElapsedMilliseconds, body);
                }
                catch
                {
                    // The status still classifies the failure, so report it with an empty body.
                    logger.LogError("HTTP error {statusCode} after {elapsedMilliseconds} ms", response.StatusCode, stopwatch.ElapsedMilliseconds);
                }
                throw (classifyError ?? JinagaHttpException.ForResponse)(response.StatusCode, body, requestUri);
            }
            else
            {
                logger.LogTrace("HTTP response {statusCode} after {elapsedMilliseconds} ms", response.StatusCode, stopwatch.ElapsedMilliseconds);
            }
        }
    }
}
