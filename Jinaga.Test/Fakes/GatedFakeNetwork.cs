#nullable enable

using Jinaga.Facts;
using Jinaga.Projections;
using Jinaga.Services;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Jinaga.Test.Fakes
{
    /// <summary>
    /// A fake network that records the facts of every post and can hold each post open
    /// until the test releases it.
    /// </summary>
    /// <remarks>
    /// Holding a post is how a test puts a second caller at the outbound queue while the
    /// first caller's post is still in flight, which is the interleaving an application
    /// reaches by uploading content from a subscription handler, or by saving two facts
    /// at once. The hold is released for every post at once, and it ignores the
    /// cancellation token, so cancelling one caller cannot end another caller's post.
    /// </remarks>
    internal class GatedFakeNetwork : INetwork
    {
        private readonly object mutex = new object();
        private readonly List<ImmutableList<string>> posts = new List<ImmutableList<string>>();
        private readonly HashSet<int> failingPosts = new HashSet<int>();
        private TaskCompletionSource<bool> hold = Released();
        private int inFlight;
        private int maxInFlight;

#pragma warning disable CS0067 // Event is never used; required to satisfy INetwork
        public event INetwork.AuthenticationStateChanged? OnAuthenticationStateChanged;
#pragma warning restore CS0067

        /// <summary>
        /// The identifiers each post carried, in the order the posts started. A post is
        /// recorded when it starts, so one the test is holding is already here.
        /// </summary>
        public ImmutableList<ImmutableList<string>> Posts
        {
            get
            {
                lock (mutex)
                {
                    return posts.ToImmutableList();
                }
            }
        }

        /// <summary>
        /// The most posts that were ever in flight at one time.
        /// </summary>
        public int MaxConcurrentPosts
        {
            get
            {
                lock (mutex)
                {
                    return maxInFlight;
                }
            }
        }

        /// <summary>
        /// How many posts carried the fact with this identifier. More than one means the
        /// same fact was sent to the replicator twice.
        /// </summary>
        public int PostsCarrying(string identifier) =>
            Posts.Count(post => post.Contains(identifier));

        /// <summary>
        /// Causes the post at the given position, counted from one over the life of this
        /// fake, to throw once the hold on it is released.
        /// </summary>
        public void FailPost(int postNumber)
        {
            lock (mutex)
            {
                failingPosts.Add(postNumber);
            }
        }

        /// <summary>
        /// Holds every post, from the next one onwards, until <see cref="ReleasePosts"/>.
        /// </summary>
        public void HoldPosts()
        {
            lock (mutex)
            {
                if (hold.Task.IsCompleted)
                {
                    hold = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                }
            }
        }

        public void ReleasePosts()
        {
            TaskCompletionSource<bool> held;
            lock (mutex)
            {
                held = hold;
            }
            held.TrySetResult(true);
        }

        /// <summary>
        /// Waits for this many posts to have started, and reports whether they did inside
        /// the timeout. A test that expects none gives it the window in which the behavior
        /// it is looking for would appear, and reads false as "it did not happen".
        /// </summary>
        public Task<bool> WaitForPosts(int count, TimeSpan timeout) =>
            WaitFor(() => posts.Count >= count, timeout);

        /// <summary>
        /// Waits for this many posts to be in flight at one time, and reports whether they
        /// were inside the timeout.
        /// </summary>
        public Task<bool> WaitForConcurrentPosts(int count, TimeSpan timeout) =>
            WaitFor(() => maxInFlight >= count, timeout);

        private async Task<bool> WaitFor(Func<bool> condition, TimeSpan timeout)
        {
            var stopwatch = Stopwatch.StartNew();
            while (true)
            {
                lock (mutex)
                {
                    if (condition())
                    {
                        return true;
                    }
                }
                if (stopwatch.Elapsed >= timeout)
                {
                    return false;
                }
                await Task.Delay(5).ConfigureAwait(false);
            }
        }

        public async Task Save(FactGraph graph, CancellationToken cancellationToken)
        {
            Task held;
            int postNumber;
            bool fails;
            lock (mutex)
            {
                posts.Add(IdentifiersIn(graph));
                postNumber = posts.Count;
                inFlight++;
                if (inFlight > maxInFlight)
                {
                    maxInFlight = inFlight;
                }
                held = hold.Task;
                fails = failingPosts.Contains(postNumber);
            }
            try
            {
                await held.ConfigureAwait(false);
            }
            finally
            {
                lock (mutex)
                {
                    inFlight--;
                }
            }
            if (fails)
            {
                throw new InvalidOperationException($"Simulated failure of post {postNumber}.");
            }
        }

        /// <summary>
        /// The identifiers of the facts in the graph that have one, which is every fact the
        /// tests using this fake create.
        /// </summary>
        private static ImmutableList<string> IdentifiersIn(FactGraph graph) =>
            graph.FactReferences
                .Select(reference => graph.GetFact(reference).GetFieldValue("identifier"))
                .Where(value => value is FieldValueString)
                .Select(value => value.StringValue)
                .ToImmutableList();

        public Task<(ImmutableList<string> feeds, ImmutableList<FeedDecision> decisions)> Feeds(FactReferenceTuple givenTuple, Specification specification, CancellationToken cancellationToken)
        {
            throw new NotImplementedException();
        }

        public Task<(ImmutableList<FactReference> references, string bookmark)> FetchFeed(string feed, string bookmark, CancellationToken cancellationToken)
        {
            throw new NotImplementedException();
        }

        public Task<FactGraph> Load(ImmutableList<FactReference> factReferences, CancellationToken cancellationToken)
        {
            throw new NotImplementedException();
        }

        public Task<(FactGraph graph, UserProfile profile)> Login(CancellationToken cancellationToken)
        {
            throw new NotImplementedException();
        }

        public void StreamFeed(string feed, string bookmark, CancellationToken cancellationToken, Func<ImmutableList<FactReference>, string, Task> onResponse, Action<Exception> onError)
        {
            throw new NotImplementedException();
        }

        private static TaskCompletionSource<bool> Released()
        {
            var source = new TaskCompletionSource<bool>();
            source.SetResult(true);
            return source;
        }
    }
}
