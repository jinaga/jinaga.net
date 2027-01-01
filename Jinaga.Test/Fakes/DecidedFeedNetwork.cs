using Jinaga.Facts;
using Jinaga.Projections;
using Jinaga.Services;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Jinaga.Test.Fakes
{
    /// <summary>
    /// A fake network that answers a declaration with the decisions a test chose, and leaves
    /// every stream it opens for the test to drive. A replicator that permits a feed only
    /// while a condition holds answers the declaration, then holds the feed's stream open and
    /// sends nothing until a fact satisfies the condition, so a stream here sends nothing
    /// until the test delivers on it.
    /// </summary>
    internal class DecidedFeedNetwork : INetwork
    {
        private readonly object gate = new object();
        private readonly List<FeedDecision> decisions = new List<FeedDecision>();
        private readonly List<OpenStream> streams = new List<OpenStream>();
        private readonly Dictionary<string, Exception> failOnOpen = new Dictionary<string, Exception>();
        private readonly List<(string feed, int threshold, TaskCompletionSource<bool> waiter)> streamWaiters =
            new List<(string, int, TaskCompletionSource<bool>)>();
        private readonly TaskCompletionSource<bool> declared =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private FactGraph uploadedGraph = FactGraph.Empty;
        private Task answerDeclarations = Task.CompletedTask;
        private bool observeDeclarationToken = false;
        private int feedsCallCount = 0;

#pragma warning disable CS0067
        public event INetwork.AuthenticationStateChanged? OnAuthenticationStateChanged;
#pragma warning restore CS0067

        /// <summary>
        /// The graph that answers a load, whatever references the load asks for.
        /// </summary>
        public FactGraph ResponseGraph { get; set; } = FactGraph.Empty;

        /// <summary>
        /// Everything the client has uploaded, so a test can show that a fact left in the
        /// outbound queue reached the network.
        /// </summary>
        public FactGraph UploadedGraph
        {
            get { lock (gate) { return uploadedGraph; } }
        }

        /// <summary>
        /// The number of times the specification has been declared.
        /// </summary>
        public int FeedsCallCount
        {
            get { lock (gate) { return feedsCallCount; } }
        }

        /// <summary>
        /// Completes once the specification has been declared.
        /// </summary>
        public Task Declared => declared.Task;

        /// <summary>
        /// Holds the answer to every declaration until the task completes. A network may or may
        /// not end the hold when the caller's token is cancelled, so the test chooses.
        /// </summary>
        public DecidedFeedNetwork HoldDeclarationsUntil(Task release, bool observeToken = false)
        {
            answerDeclarations = release;
            observeDeclarationToken = observeToken;
            return this;
        }

        /// <summary>
        /// Adds a feed the declaration answers with, and what the replicator decided about it.
        /// </summary>
        public DecidedFeedNetwork Declare(string feed, DistributionDecision decision, DistributionDenialCode? code = null)
        {
            lock (gate)
            {
                decisions.Add(new FeedDecision
                {
                    Feed = feed,
                    Decision = decision,
                    Code = code,
                    Reason = $"Fake network: {decision}."
                });
            }
            return this;
        }

        /// <summary>
        /// Changes what the replicator decides about a feed it has already answered for, as it
        /// does once a fact grants the caller access. The feed keeps its place in the list, so
        /// later declarations answer with the same feed and the new decision.
        /// </summary>
        public void Redecide(string feed, DistributionDecision decision, DistributionDenialCode? code = null)
        {
            lock (gate)
            {
                int index = decisions.FindIndex(decision_ => decision_.Feed == feed);
                if (index < 0)
                {
                    throw new InvalidOperationException($"No decision has been declared for {feed}.");
                }
                decisions[index] = new FeedDecision
                {
                    Feed = feed,
                    Decision = decision,
                    Code = code,
                    Reason = $"Fake network: {decision}."
                };
            }
        }

        /// <summary>
        /// Every stream opened on this feed reports the error rather than staying open, as a
        /// replicator that refuses the connection does.
        /// </summary>
        public void FailEveryStreamOn(string feed, Exception ex)
        {
            lock (gate)
            {
                failOnOpen[feed] = ex;
            }
        }

        /// <summary>
        /// The streams opened on a feed, in the order they opened.
        /// </summary>
        public ImmutableList<OpenStream> StreamsOn(string feed)
        {
            lock (gate)
            {
                return streams.Where(stream => stream.Feed == feed).ToImmutableList();
            }
        }

        /// <summary>
        /// Completes once at least <paramref name="count"/> streams have been opened on the feed.
        /// </summary>
        public Task StreamsOpenedOn(string feed, int count)
        {
            lock (gate)
            {
                if (streams.Count(stream => stream.Feed == feed) >= count)
                {
                    return Task.CompletedTask;
                }
                var waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                streamWaiters.Add((feed, count, waiter));
                return waiter.Task;
            }
        }

        /// <summary>
        /// Delivers a response on the stream most recently opened on the feed.
        /// </summary>
        public Task Deliver(string feed, ImmutableList<FactReference> references, string bookmark)
        {
            return Latest(feed).OnResponse(references, bookmark);
        }

        /// <summary>
        /// Reports an error on the stream most recently opened on the feed.
        /// </summary>
        public void Fail(string feed, Exception ex)
        {
            Latest(feed).OnError(ex);
        }

        private OpenStream Latest(string feed)
        {
            lock (gate)
            {
                var stream = streams.LastOrDefault(open => open.Feed == feed);
                if (stream == null)
                {
                    throw new InvalidOperationException($"No stream has been opened on {feed}.");
                }
                return stream;
            }
        }

        public Task<(FactGraph graph, UserProfile profile)> Login(CancellationToken cancellationToken)
        {
            throw new NotImplementedException();
        }

        public async Task<(ImmutableList<string> feeds, ImmutableList<FeedDecision> decisions)> Feeds(FactReferenceTuple givenTuple, Specification specification, CancellationToken cancellationToken)
        {
            ImmutableList<FeedDecision> answer;
            lock (gate)
            {
                feedsCallCount++;
                answer = decisions.ToImmutableList();
            }
            declared.TrySetResult(true);
            await answerDeclarations.WaitAsync(observeDeclarationToken ? cancellationToken : CancellationToken.None);
            return (answer.Select(decision => decision.Feed).ToImmutableList(), answer);
        }

        public Task<(ImmutableList<FactReference> references, string bookmark)> FetchFeed(string feed, string bookmark, CancellationToken cancellationToken)
        {
            return Task.FromResult((ImmutableList<FactReference>.Empty, bookmark));
        }

        public void StreamFeed(string feed, string bookmark, CancellationToken cancellationToken, Func<ImmutableList<FactReference>, string, Task> onResponse, Action<Exception> onError)
        {
            Exception? failure;
            lock (gate)
            {
                streams.Add(new OpenStream(feed, bookmark, cancellationToken, onResponse, onError));
                int opened = streams.Count(stream => stream.Feed == feed);
                foreach (var released in streamWaiters.Where(w => w.feed == feed && w.threshold <= opened).ToList())
                {
                    released.waiter.SetResult(true);
                }
                streamWaiters.RemoveAll(w => w.feed == feed && w.threshold <= opened);
                failOnOpen.TryGetValue(feed, out failure);
            }

            if (failure != null)
            {
                onError(failure);
            }
        }

        public Task<FactGraph> Load(ImmutableList<FactReference> factReferences, CancellationToken cancellationToken)
        {
            return Task.FromResult(ResponseGraph);
        }

        public Task Save(FactGraph graph, CancellationToken cancellationToken)
        {
            lock (gate)
            {
                uploadedGraph = uploadedGraph.AddGraph(graph);
            }
            return Task.CompletedTask;
        }

        /// <summary>
        /// One stream the client opened, and the callbacks it opened it with.
        /// </summary>
        internal class OpenStream
        {
            public OpenStream(string feed, string bookmark, CancellationToken cancellationToken,
                Func<ImmutableList<FactReference>, string, Task> onResponse, Action<Exception> onError)
            {
                Feed = feed;
                Bookmark = bookmark;
                CancellationToken = cancellationToken;
                OnResponse = onResponse;
                OnError = onError;
            }

            public string Feed { get; }
            public string Bookmark { get; }

            /// <summary>
            /// The token the client opened the stream with. It is cancelled when the client
            /// closes the stream, which is how a stop reaches the replicator.
            /// </summary>
            public CancellationToken CancellationToken { get; }

            public Func<ImmutableList<FactReference>, string, Task> OnResponse { get; }
            public Action<Exception> OnError { get; }
        }
    }
}
