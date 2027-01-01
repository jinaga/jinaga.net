using Jinaga.Facts;
using Jinaga.Identity;
using Jinaga.Projections;
using Jinaga.Services;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace Jinaga.Managers
{
    class NetworkManager
    {
        private readonly INetwork network;
        private readonly IStore store;
        private readonly ILogger logger;
        private readonly Func<FactGraph, CancellationToken, Task> saveAndNotify;
        private readonly int maxBatchSize;
        private readonly IIdentitySource? identitySource;

        /// <summary>
        /// The one fact type the hold rule exempts. A Jinaga.User has no predecessors,
        /// so no authorization rule can tie it to a set of authors other than the user
        /// it names.
        /// </summary>
        private const string UserFactType = UserFact.Type;

        private ImmutableDictionary<string, Task<(ImmutableList<string> feeds, ImmutableList<FeedDecision> decisions)>> feedsCache =
            ImmutableDictionary<string, Task<(ImmutableList<string> feeds, ImmutableList<FeedDecision> decisions)>>.Empty;
        private ImmutableDictionary<string, Task> activeFeeds =
            ImmutableDictionary<string, Task>.Empty;
        private ImmutableDictionary<string, Subscriber> subscribers =
            ImmutableDictionary<string, Subscriber>.Empty;

        /// <summary>
        /// Cancelled when the client this manager serves is unloaded, which ends every
        /// subscription that is still in flight, whatever it is waiting for.
        /// </summary>
        /// <remarks>
        /// It is not disposed, because a subscription can still be linking to its token. It has
        /// no timer, so there is nothing to dispose of.
        /// </remarks>
        private readonly CancellationTokenSource unload = new CancellationTokenSource();
        private int fetchCount = 0;
        private LoadBatch? currentBatch = null;
        private JinagaStatus status = JinagaStatus.Default;
        private ImmutableQueue<JinagaStatus> undeliveredStatuses = ImmutableQueue<JinagaStatus>.Empty;
        private bool deliveringStatuses = false;

        /// <summary>
        /// Held for the one step that reads the outbound queue, posts a batch and
        /// acknowledges it.
        /// </summary>
        /// <remarks>
        /// Two paths reach <see cref="Save"/> independently: a fact saved on a store that is
        /// not persistent posts the queue on the caller's own thread, and the queue processor
        /// posts it on its loop. Without this, a second caller read the queue while the first
        /// caller's post was still in flight and posted the same facts again.
        ///
        /// A caller that waited reads the queue again rather than joining the pass it waited
        /// for, because its own fact may have been queued after that pass read the queue.
        ///
        /// The step is the read, the post and the acknowledgement, and nothing else. Status is
        /// reported with no caller in it, so a save never waits for a status handler that
        /// another save is running.
        /// </remarks>
        private readonly SemaphoreSlim savePass = new SemaphoreSlim(1, 1);

        public event JinagaStatusChanged? OnStatusChanged;
        public event DistributionDiagnosticHandler? OnDistributionDiagnostic;

        public NetworkManager(INetwork network, IStore store, ILoggerFactory loggerFactory, Func<FactGraph, CancellationToken, Task> saveAndNotify, int maxBatchSize)
            : this(network, store, loggerFactory, saveAndNotify, maxBatchSize, null)
        {
        }

        /// <param name="identitySource">Reports who is logged in, or null if the client cannot tell</param>
        internal NetworkManager(INetwork network, IStore store, ILoggerFactory loggerFactory, Func<FactGraph, CancellationToken, Task> saveAndNotify, int maxBatchSize, IIdentitySource? identitySource)
        {
            if (maxBatchSize <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxBatchSize), maxBatchSize, "The maximum batch size must be greater than zero.");

            this.network = network;
            this.store = store;
            this.logger = loggerFactory.CreateLogger<NetworkManager>();
            this.saveAndNotify = saveAndNotify;
            this.maxBatchSize = maxBatchSize;
            this.identitySource = identitySource;

            network.OnAuthenticationStateChanged += SetAuthenticationState;
        }

        public async Task<(FactGraph graph, UserProfile profile)> Login(CancellationToken cancellationToken)
        {
            return await network.Login(cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Uploads the queued facts that may travel under the user who is logged in now.
        ///
        /// A fact another user saved stays in the queue, unless it is a <c>Jinaga.User</c>,
        /// which anybody may introduce. Held facts are not counted in the queue length that
        /// <see cref="JinagaStatus.QueueLength"/> reports, which is what this pass can send;
        /// they are counted in <see cref="JinagaStatus.HeldLength"/>, which every status this
        /// pass reports carries, including the one it reports when nothing is sendable.
        /// </summary>
        public async Task Save(CancellationToken cancellationToken)
        {
            // The user the facts are sent under. Every attempt to send checks
            // that this user is still the one logged in, so a fact cannot leave
            // under the token of a user who logged in while it was being sent.
            var uploader = identitySource?.CurrentUser?.publicKey;
            // Read before the first pass, so that the application learns a save has started,
            // and how much is waiting, before the facts go out rather than after. Each pass
            // reads the queue again for itself, because another caller may have sent some of
            // it in the meantime.
            var classification = await Classify(uploader, cancellationToken).ConfigureAwait(false);
            // The one classification this report comes from, so the queue length and the held
            // length cannot come from two different readings of the queue.
            int heldLength = classification.Held.Count;
            int queueLength = classification.Sendable.Facts.Count;
            if (queueLength == 0)
            {
                SetSaveStatus(false, null, 0, heldLength);
                return;
            }
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            logger.LogInformation("Save started with {0} facts.", queueLength);
            SetSaveStatus(true, null, queueLength, heldLength);

            int remaining = queueLength;
            try
            {
                // Send the facts in batches, so that a queue which has grown
                // past a request size limit between here and the replicator
                // still drains. A batch that succeeds is acknowledged, so a
                // failure part way through leaves the batches that succeeded
                // out of the queue and the rest in it.
                //
                // One batch is one pass of the step that only one caller is in, so the status
                // between two batches is reported with no caller in it.
                while (true)
                {
                    var pass = await SendOneBatch(uploader, cancellationToken).ConfigureAwait(false);
                    heldLength = pass.HeldLength;
                    remaining = pass.Remaining;
                    if (remaining == 0)
                    {
                        break;
                    }
                    SetSaveStatus(true, null, remaining, heldLength);
                }
                logger.LogInformation("Save completed after {elapsedMilliseconds} ms.", stopwatch.ElapsedMilliseconds);
                SetSaveStatus(false, null, 0, heldLength);
            }
            catch (UploaderChangedException)
            {
                // Not a failure. The facts that were not sent stay queued, and
                // the change of user has already scheduled the queue to be
                // processed again under whoever is logged in now.
                logger.LogInformation("Save stopped after {elapsedMilliseconds} ms because the user changed.", stopwatch.ElapsedMilliseconds);
                SetSaveStatus(false, null, remaining, heldLength);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Save failed after {elapsedMilliseconds} ms.", stopwatch.ElapsedMilliseconds);
                SetSaveStatus(false, ex, remaining, heldLength);
                throw;
            }
        }

        /// <summary>
        /// Reads the outbound queue, posts its first batch and acknowledges it, with no other
        /// caller in the same step.
        /// </summary>
        /// <remarks>
        /// The read and the acknowledgement are inside the step with the post between them,
        /// which is what keeps a fact from being posted twice: a caller that waited reads the
        /// queue only after the pass it waited for acknowledged what it sent.
        ///
        /// A caller cancelled while it waits ends its own wait and leaves the pass in progress
        /// alone. A pass that throws releases the step with its batch still queued, so the
        /// caller that waited reads that batch and makes its own attempt.
        /// </remarks>
        /// <param name="uploader">Public key of the user the facts are sent under, or null</param>
        /// <param name="cancellationToken">To cancel the wait and the post</param>
        /// <returns>What this pass left in the queue, and what is held for another user</returns>
        private async Task<SavePass> SendOneBatch(string? uploader, CancellationToken cancellationToken)
        {
            await savePass.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var classification = await Classify(uploader, cancellationToken).ConfigureAwait(false);
                int heldLength = classification.Held.Count;
                var queue = classification.Sendable;
                if (queue.Facts.Count == 0)
                {
                    // Nothing was waiting, or the pass this caller waited for sent what it
                    // came to send.
                    return new SavePass(0, heldLength);
                }
                var batch = SplitIntoBatches(queue).First();
                if (batch.Graph.FactReferences.Count > 0)
                {
                    // Checked here for an INetwork that does not check each
                    // attempt itself; HttpNetwork checks again before every one.
                    UploaderChangedException.ThrowIfChanged(identitySource, uploader);
                    await network.Save(batch.Graph, uploader, cancellationToken).ConfigureAwait(false);
                }
                await store.AcknowledgeQueue(batch.Facts).ConfigureAwait(false);
                return new SavePass(queue.Facts.Count - batch.Count, heldLength);
            }
            finally
            {
                savePass.Release();
            }
        }

        /// <summary>
        /// What one pass over the outbound queue left behind, counted from the one reading of
        /// the queue that pass made.
        /// </summary>
        private readonly struct SavePass
        {
            /// <summary>
            /// The sendable facts still in the queue after this pass's batch. Zero ends the
            /// save, whether because the batch drained the queue or because there was nothing
            /// to send.
            /// </summary>
            public int Remaining { get; }

            /// <summary>
            /// The facts held for another user.
            /// </summary>
            public int HeldLength { get; }

            public SavePass(int remaining, int heldLength)
            {
                Remaining = remaining;
                HeldLength = heldLength;
            }
        }

        /// <summary>
        /// Counts the facts waiting in the outbound queue, as the queue stands now and for the
        /// user who is logged in now. Reads the store only; it makes no network call.
        /// </summary>
        public async Task<UnsentFacts> GetUnsentFacts(CancellationToken cancellationToken)
        {
            var uploader = identitySource?.CurrentUser?.publicKey;
            var classification = await Classify(uploader, cancellationToken).ConfigureAwait(false);
            return new UnsentFacts(
                classification.Total,
                classification.Held.Count,
                classification.SavedByUploader.Count);
        }

        /// <summary>
        /// How the outbound queue divides for <paramref name="uploader"/>, read from the store
        /// as it stands now.
        /// </summary>
        private async Task<QueueClassification> Classify(string? uploader, CancellationToken cancellationToken)
        {
            var queue = await store.GetQueue().ConfigureAwait(false);
            return await SelectSendable(queue, uploader, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// The one classification of the outbound queue: what may be uploaded under
        /// <paramref name="uploader"/>, what is held back, and what the uploader saved.
        ///
        /// A queued fact is held when somebody saved it and the uploader is not among them, so
        /// a fact another user saved is never signed with the uploader's key. A fact whose type
        /// is <c>Jinaga.User</c> is the one exemption, and it is never held: it has no
        /// predecessors, so no rule can tie it to a set of authors other than the user it
        /// names, and a replicator admitting it from anyone keeps no signature for it. Holding
        /// one would hold every other user's fact that mentions it, possibly for good.
        /// A fact nobody saved goes under whoever is logged in.
        ///
        /// A fact is sent only if it and every queued ancestor in its graph may be, because the
        /// ancestors travel in the same request. A fact kept back for that reason is held too:
        /// held and sendable divide the queue in two.
        /// </summary>
        private async Task<QueueClassification> SelectSendable(QueuedFacts queue, string? uploader, CancellationToken cancellationToken)
        {
            // An indivisible queue comes from a store that records no savers,
            // and holding any of it back would split it.
            if (queue.Facts.IsEmpty || queue.IsIndivisible)
            {
                return QueueClassification.SendTheWholeQueue(queue);
            }

            var queuedReferences = queue.Facts
                .Select(fact => fact.Reference)
                .ToImmutableList();
            var savers = await store.LoadSavers(queuedReferences, cancellationToken).ConfigureAwait(false);
            if (savers.IsEmpty)
            {
                return QueueClassification.SendTheWholeQueue(queue);
            }

            // Nobody logged in has saved nothing, so there is nothing to lose by logging out.
            // A Jinaga.User is left out for the reason it is never held below: anybody may
            // upload one, so the next user sends it.
            var savedByUploader = uploader == null
                ? ImmutableList<QueuedFact>.Empty
                : queue.Facts
                    .Where(fact => fact.Reference.Type != UserFactType &&
                        savers.TryGetValue(fact.Reference, out var saversOfFact) &&
                        saversOfFact.Contains(uploader))
                    .ToImmutableList();

            var heldDirectly = new HashSet<FactReference>();
            foreach (var reference in queuedReferences)
            {
                if (savers.TryGetValue(reference, out var saversOfFact) &&
                    !saversOfFact.IsEmpty &&
                    (uploader == null || !saversOfFact.Contains(uploader)) &&
                    reference.Type != UserFactType)
                {
                    heldDirectly.Add(reference);
                }
            }
            if (heldDirectly.Count == 0)
            {
                return new QueueClassification(queue, queue, ImmutableList<QueuedFact>.Empty, savedByUploader);
            }

            var available = new HashSet<FactReference>(queue.Graph.FactReferences);
            var sendable = ImmutableList.CreateBuilder<QueuedFact>();
            var held = ImmutableList.CreateBuilder<QueuedFact>();
            foreach (var fact in queue.Facts)
            {
                if (heldDirectly.Contains(fact.Reference) ||
                    HasAncestorIn(queue.Graph, available, fact.Reference, heldDirectly))
                {
                    held.Add(fact);
                }
                else
                {
                    sendable.Add(fact);
                }
            }
            return new QueueClassification(
                queue,
                new QueuedFacts(queue.Graph, sendable.ToImmutable()),
                held.ToImmutable(),
                savedByUploader);
        }

        /// <summary>
        /// One reading of the outbound queue, divided for one uploader. Everything the client
        /// reports about the queue is counted from this, so no count can disagree with what
        /// the next save sends.
        /// </summary>
        private class QueueClassification
        {
            /// <summary>
            /// The queue as the store returned it, before anything was held back.
            /// </summary>
            public QueuedFacts Queue { get; }

            /// <summary>
            /// The facts this uploader may send, with the whole queue's graph.
            /// </summary>
            public QueuedFacts Sendable { get; }

            /// <summary>
            /// The facts held for another user, whether held in their own right or because a
            /// queued ancestor is held.
            /// </summary>
            public ImmutableList<QueuedFact> Held { get; }

            /// <summary>
            /// The queued facts this replica saw the uploader save. Empty when nobody is
            /// logged in.
            /// </summary>
            public ImmutableList<QueuedFact> SavedByUploader { get; }

            /// <summary>
            /// Every fact in the queue, whoever saved it.
            /// </summary>
            public int Total => Queue.Facts.Count;

            public QueueClassification(QueuedFacts queue, QueuedFacts sendable, ImmutableList<QueuedFact> held, ImmutableList<QueuedFact> savedByUploader)
            {
                Queue = queue;
                Sendable = sendable;
                Held = held;
                SavedByUploader = savedByUploader;
            }

            /// <summary>
            /// A queue with nothing to route by: every fact goes under whoever is logged in,
            /// and the client knows of no saver to attribute one to.
            /// </summary>
            public static QueueClassification SendTheWholeQueue(QueuedFacts queue) =>
                new QueueClassification(queue, queue, ImmutableList<QueuedFact>.Empty, ImmutableList<QueuedFact>.Empty);
        }

        /// <summary>
        /// Whether any strict ancestor of the fact, as the graph records it, is in the set.
        /// </summary>
        private static bool HasAncestorIn(FactGraph graph, HashSet<FactReference> available, FactReference reference, HashSet<FactReference> set)
        {
            var visited = new HashSet<FactReference>();
            var pending = new Stack<FactReference>();
            pending.Push(reference);
            while (pending.Count > 0)
            {
                var current = pending.Pop();
                if (!available.Contains(current))
                {
                    continue;
                }
                foreach (var predecessor in graph.GetFact(current).GetAllPredecessorReferences())
                {
                    if (set.Contains(predecessor))
                    {
                        return true;
                    }
                    if (visited.Add(predecessor))
                    {
                        pending.Push(predecessor);
                    }
                }
            }
            return false;
        }

        private class SaveBatch
        {
            public FactGraph Graph { get; }

            /// <summary>
            /// The queue entries this batch covers, which are the ones to
            /// acknowledge once it has been sent.
            /// </summary>
            public ImmutableList<QueuedFact> Facts { get; }

            public int Count => Facts.Count;

            public SaveBatch(FactGraph graph, ImmutableList<QueuedFact> facts)
            {
                Graph = graph;
                Facts = facts;
            }
        }

        /// <summary>
        /// Divides the queue into consecutive batches of at most maxBatchSize
        /// facts, oldest first.
        ///
        /// A batch carries the ancestors of the facts it sends, including ones
        /// an earlier batch already sent, because the graph wire format names a
        /// predecessor by its position within the same request. The bound
        /// therefore applies to the whole request rather than to the facts that
        /// are new to it, which is what makes it a bound on request size.
        ///
        /// A single queued fact whose ancestors already exceed the bound is
        /// sent on its own and over the bound, so that the queue still drains.
        /// </summary>
        private IEnumerable<SaveBatch> SplitIntoBatches(QueuedFacts queue)
        {
            // A queue from a store built against an earlier Jinaga has one
            // bookmark for the whole graph, so it goes in one request, as it
            // did before batching.
            if (queue.IsIndivisible)
            {
                yield return new SaveBatch(queue.Graph, queue.Facts);
                yield break;
            }

            // A store can report a queued fact that its graph does not carry,
            // if an ancestor of that fact is missing. Such a fact could not be
            // sent before this change either, so the bookmark still moves past
            // it rather than stalling the queue on it.
            var available = new HashSet<FactReference>(queue.Graph.FactReferences);

            int index = 0;
            while (index < queue.Facts.Count)
            {
                var graph = FactGraph.Empty;
                var included = new HashSet<FactReference>();
                var facts = ImmutableList.CreateBuilder<QueuedFact>();
                while (index < queue.Facts.Count)
                {
                    var reference = queue.Facts[index].Reference;
                    if (available.Contains(reference))
                    {
                        var additions = AncestorsNotIncluded(queue.Graph, reference, included);
                        if (facts.Count > 0 && included.Count + additions.Count > maxBatchSize)
                        {
                            break;
                        }
                        foreach (var addition in additions)
                        {
                            graph = graph.Add(queue.Graph.GetEnvelope(addition));
                            included.Add(addition);
                        }
                    }
                    facts.Add(queue.Facts[index]);
                    index++;
                }
                if (included.Count > maxBatchSize)
                {
                    logger.LogWarning("A queued fact and its ancestors are {0} facts, which exceeds the maximum batch size of {1}. Sending it as one batch.", included.Count, maxBatchSize);
                }
                yield return new SaveBatch(graph, facts.ToImmutable());
            }
        }

        /// <summary>
        /// The fact and the ancestors it needs that the batch does not already
        /// have, in topological order.
        /// </summary>
        private static ImmutableList<FactReference> AncestorsNotIncluded(FactGraph graph, FactReference reference, HashSet<FactReference> included)
        {
            var additions = ImmutableList.CreateBuilder<FactReference>();
            var visited = new HashSet<FactReference>();
            Visit(graph, reference, included, visited, additions);
            return additions.ToImmutable();
        }

        private static void Visit(FactGraph graph, FactReference reference, HashSet<FactReference> included, HashSet<FactReference> visited, ImmutableList<FactReference>.Builder additions)
        {
            if (included.Contains(reference) || !visited.Add(reference))
            {
                return;
            }
            foreach (var predecessor in graph.GetFact(reference).GetAllPredecessorReferences())
            {
                Visit(graph, predecessor, included, visited, additions);
            }
            additions.Add(reference);
        }

        /// <returns>Whether the replicator answered every feed of the specification authorized</returns>
        public async Task<bool> Fetch(FactReferenceTuple givenTuple, Specification specification, DistributionOperation operation, Action<DistributionDiagnostic>? collectDiagnostic, bool throwOnStructuralDenial, CancellationToken cancellationToken)
        {
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            SetLoadStatus(true, null);

            // The replicator's decisions are reported once per call, however many times the
            // feed list is resolved below.
            var report = ReportOnce(operation, collectDiagnostic);

            // Retry once. A feed might be cached and need to be removed and re-added.
            int retryCount = 2;

            while (true)
            {
                try
                {
                    return await FetchInternal(givenTuple, specification, operation, report, throwOnStructuralDenial, stopwatch, cancellationToken).ConfigureAwait(false);
                }
                catch (DistributionDeniedException ex)
                {
                    // A structural denial is the replicator's settled answer, not a transient
                    // failure, so retrying it would only ask the same question again.
                    logger.LogError(ex, "Fetch was denied after {elapsedMilliseconds} ms.", stopwatch.ElapsedMilliseconds);
                    SetLoadStatus(false, ex);
                    throw;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // The caller gave up. That is not a failure to report, or to try again.
                    logger.LogInformation("Fetch cancelled after {elapsedMilliseconds} ms.", stopwatch.ElapsedMilliseconds);
                    SetLoadStatus(false, null);
                    throw;
                }
                catch (Exception ex)
                {
                    retryCount--;
                    if (retryCount > 0)
                    {
                        logger.LogWarning(ex, "Fetch failed after {elapsedMilliseconds} ms. Retrying.", stopwatch.ElapsedMilliseconds);
                    }
                    else
                    {
                        logger.LogError(ex, "Fetch failed after {elapsedMilliseconds} ms.", stopwatch.ElapsedMilliseconds);
                        SetLoadStatus(false, ex);
                        throw;
                    }
                }
            }
        }

        /// <returns>Whether the replicator answered every feed of the specification authorized</returns>
        private async Task<bool> FetchInternal(FactReferenceTuple givenTuple, Specification specification, DistributionOperation operation, Action<Specification, ImmutableList<FeedDecision>> report, bool throwOnStructuralDenial, Stopwatch stopwatch, CancellationToken cancellationToken)
        {
            var reducedSpecification = specification.Reduce();
            var (feeds, decisions) = await GetFeedsFromCache(givenTuple, reducedSpecification, cancellationToken).ConfigureAwait(false);
            report(reducedSpecification, decisions);
            if (throwOnStructuralDenial)
            {
                ThrowIfStructurallyDenied(operation, reducedSpecification, decisions);
            }
            logger.LogInformation("Fetch from {0} feeds.", feeds.Count);

            // Fork to fetch from each feed.
            var tasks = feeds.Select(feed =>
            {
                lock (this)
                {
                    if (activeFeeds.TryGetValue(feed, out var task))
                    {
                        return task;
                    }
                    else
                    {
                        task = Task.Run(() => ProcessFeed(feed, cancellationToken));
                        activeFeeds = activeFeeds.Add(feed, task);
                        return task;
                    }
                }
            });

            try
            {
                await Task.WhenAll(tasks).ConfigureAwait(false);
                logger.LogInformation("Fetch completed after {elapsedMilliseconds} ms.", stopwatch.ElapsedMilliseconds);
                SetLoadStatus(false, null);
                return AllAuthorized(decisions);
            }
            catch
            {
                // If any feed fails, then remove the specification from the cache.
                RemoveFeedsFromCache(givenTuple, reducedSpecification);
                throw;
            }
        }

        /// <returns>The feeds subscribed to, and whether the replicator answered every one authorized</returns>
        /// <exception cref="OperationCanceledException">
        /// The caller cancelled its token, or the client was unloaded, before the feeds had
        /// answered. The caller holds no feed.
        /// </exception>
        public async Task<(ImmutableList<string> feeds, bool allAuthorized)> Subscribe(FactReferenceTuple givenTuple, Specification specification, CancellationToken callerToken)
        {
            // Unloading the client ends the subscription exactly as its caller giving up does.
            using var ending = CancellationTokenSource.CreateLinkedTokenSource(callerToken, unload.Token);
            var cancellationToken = ending.Token;

            var stopwatch = System.Diagnostics.Stopwatch.StartNew();

            // The replicator's decisions are reported once per call, however many times the
            // feed list is resolved below.
            var report = ReportOnce(DistributionOperation.Subscribe, null);

            // Retry once. A feed might be cached and need to be removed and re-added.
            int retryCount = 2;

            while (true)
            {
                try
                {
                    // An attempt that failed just before the subscription ended is not followed
                    // by another, which would ask the replicator on behalf of nobody.
                    cancellationToken.ThrowIfCancellationRequested();
                    return await SubscribeInternal(givenTuple, specification, report, stopwatch, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // The caller gave up, or the client was unloaded. That is not a failure to
                    // report, or to try again.
                    logger.LogInformation("Subscribe cancelled after {elapsedMilliseconds} ms.", stopwatch.ElapsedMilliseconds);
                    throw;
                }
                catch (Exception ex)
                {
                    retryCount--;
                    if (retryCount > 0)
                    {
                        logger.LogWarning(ex, "Subscribe failed after {elapsedMilliseconds} ms. Retrying.", stopwatch.ElapsedMilliseconds);
                    }
                    else
                    {
                        logger.LogError(ex, "Subscribe failed after {elapsedMilliseconds} ms.", stopwatch.ElapsedMilliseconds);
                        throw;
                    }
                }
            }
        }

        /// <returns>The feeds subscribed to, and whether the replicator answered every one authorized</returns>
        private async Task<(ImmutableList<string> feeds, bool allAuthorized)> SubscribeInternal(FactReferenceTuple givenTuple, Specification specification, Action<Specification, ImmutableList<FeedDecision>> report, Stopwatch stopwatch, CancellationToken cancellationToken)
        {
            var reducedSpecification = specification.Reduce();
            var (feeds, decisions) = await GetFeedsFromCache(givenTuple, reducedSpecification, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            report(reducedSpecification, decisions);
            logger.LogInformation("Subscribe to {0} feeds.", feeds.Count);

            // The reference is taken under the lock that finds the subscriber. Otherwise its
            // last caller could release it in between, and this caller would hold a reference
            // to a subscriber that nobody can find to release.
            List<(string feed, Subscriber subscriber, bool first)> subscribers;
            lock (this)
            {
                // StopAllFeeds cancels this token before it takes this lock. So a subscription
                // that gets past here adds its feeds in time for StopAllFeeds to find them, and
                // any other acquires none.
                cancellationToken.ThrowIfCancellationRequested();
                subscribers = feeds.Select(feed =>
                {
                    if (!this.subscribers.TryGetValue(feed, out var subscriber))
                    {
                        subscriber = new Subscriber(feed, this.network, this.store, this.logger, this.saveAndNotify,
                            cancellationToken => RegisterFeedsAgain(givenTuple, reducedSpecification, cancellationToken));
                        this.subscribers = this.subscribers.Add(feed, subscriber);
                    }
                    return (feed, subscriber, subscriber.AddRef());
                }).ToList();
            }

            // The replicator's decision already says whether a first response will come. A feed
            // it permits only while a condition holds, or refuses, is opened exactly as an
            // authorized one is, because the replicator holds that stream open and a later fact
            // can grant access, and it delivers when one does. But it has no first response
            // until then, so waiting for one waits for somebody to grant access. A replicator
            // that reports no decisions leaves this empty, so every feed is waited for, as it
            // was before decisions existed.
            var feedsWithoutAFirstResponse = decisions
                .Where(decision => decision.Decision != DistributionDecision.Authorized)
                .Select(decision => decision.Feed)
                .ToImmutableHashSet();

            var tasks = subscribers.Select(async entry =>
            {
                bool waitForFirstResponse = !feedsWithoutAFirstResponse.Contains(entry.feed);
                if (entry.first)
                {
                    await entry.subscriber.Start(waitForFirstResponse, cancellationToken).ConfigureAwait(false);
                }
                else if (waitForFirstResponse)
                {
                    // Another caller already opened this feed's stream, and the replicator
                    // decides per request: it can have answered that caller Reactive and this
                    // one Authorized, once a fact granted access. The stream is not opened
                    // again, so this caller waits for the first response of the one that is
                    // open rather than reporting a load the feed has not answered.
                    await entry.subscriber.FirstResponse(cancellationToken).ConfigureAwait(false);
                }
            });

            try
            {
                await Task.WhenAll(tasks);
                logger.LogInformation("Subscribe initialized after {elapsedMilliseconds} ms.", stopwatch.ElapsedMilliseconds);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Only this caller stopped waiting. Its feeds are still declared, and any other
                // caller of them still holds a reference of its own.
                this.Unsubscribe(feeds);
                throw;
            }
            catch (Exception e)
            {
                logger.LogError(e, "Subscribe failed after {elapsedMilliseconds} ms.", stopwatch.ElapsedMilliseconds);
                // If any feed fails, then remove the specification from the cache.
                this.RemoveFeedsFromCache(givenTuple, reducedSpecification);
                this.Unsubscribe(feeds);
                throw e;
            }
            return (feeds, AllAuthorized(decisions));
        }

        /// <summary>
        /// Whether the replicator answered every feed of a specification
        /// <see cref="DistributionDecision.Authorized"/>, so that the facts it sent are
        /// the whole of what this user may read. A feed answered anything else sent none
        /// of its facts, so an empty result behind one is not the specification's answer.
        /// </summary>
        private static bool AllAuthorized(ImmutableList<FeedDecision> decisions)
        {
            return decisions.All(decision => decision.Decision == DistributionDecision.Authorized);
        }

        /// <summary>
        /// Stops every feed the client still has open, whatever its reference count: cancels
        /// the stream and disposes the refresh timer.
        /// </summary>
        /// <remarks>
        /// A feed is otherwise released only by <see cref="Unsubscribe"/>, when the last
        /// observer that uses it stops. An observer that is still running when its client is
        /// unloaded never gets there, so its stream and the timer that reopens one every few
        /// minutes would outlive the client that opened them.
        ///
        /// A subscription that is still waiting, for a declaration or for a first response, is
        /// cancelled. It does not try again, so how it ends does not depend on what the
        /// replicator would have said to a client that is gone.
        /// </remarks>
        public void StopAllFeeds()
        {
            unload.Cancel();
            ImmutableDictionary<string, Subscriber> stopping;
            lock (this)
            {
                stopping = subscribers;
                subscribers = ImmutableDictionary<string, Subscriber>.Empty;
            }
            if (stopping.Count > 0)
            {
                logger.LogInformation("Stop {0} feeds that are still open.", stopping.Count);
            }
            foreach (var subscriber in stopping.Values)
            {
                subscriber.Stop();
            }
        }

        public void Unsubscribe(ImmutableList<string> feeds)
        {
            if (feeds.Count == 0)
            {
                return;
            }
            logger.LogInformation("Unsubscribe from {0} feeds.", feeds.Count);
            lock (this)
            {
                foreach (var feed in feeds)
                {
                    if (subscribers.TryGetValue(feed, out var subscriber))
                    {
                        if (subscriber.Release())
                        {
                            subscriber.Stop();
                            subscribers = subscribers.Remove(feed);
                        }
                    }
                }
            }
        }

        private async Task ProcessFeed(string feed, CancellationToken cancellationToken)
        {
            try
            {
                // Load the bookmark.
                string bookmark = await store.LoadBookmark(feed).ConfigureAwait(false);

                while (true)
                {
                    Interlocked.Increment(ref fetchCount);
                    bool decremented = false;

                    try
                    {
                        // Fetch facts from the feed starting at the bookmark.
                        (var factReferences, var nextBookmark) = await network.FetchFeed(feed, bookmark, cancellationToken).ConfigureAwait(false);

                        // If there are no facts, save the (possibly advanced) bookmark
                        // and end, so a subsequent fetch does not redundantly re-request
                        // from a stale bookmark.
                        if (factReferences.Count == 0)
                        {
                            bookmark = nextBookmark;
                            await store.SaveBookmark(feed, bookmark).ConfigureAwait(false);
                            break;
                        }

                        // Load the facts that I don't already have.
                        var knownFactReferences = await store.ListKnown(factReferences).ConfigureAwait(false);
                        var unknownFactReferences = factReferences.RemoveRange(knownFactReferences);
                        if (unknownFactReferences.Any())
                        {
                            var batch = GetCurrentBatch();
                            batch.Add(unknownFactReferences);
                            var finalFetchCount = Interlocked.Decrement(ref fetchCount);
                            decremented = true;
                            if (finalFetchCount == 0)
                            {
                                // This is the last fetch, so trigger the batch.
                                batch.Trigger();
                            }
                            await batch.Completed.ConfigureAwait(false);
                        }

                        // Update the bookmark.
                        bookmark = nextBookmark;
                        await store.SaveBookmark(feed, bookmark).ConfigureAwait(false);
                    }
                    finally
                    {
                        if (!decremented)
                        {
                            var finalFetchCount = Interlocked.Decrement(ref fetchCount);
                            if (finalFetchCount == 0)
                            {
                                lock (this)
                                {
                                    if (currentBatch != null)
                                    {
                                        // This is the last fetch, so trigger the batch.
                                        currentBatch.Trigger();
                                    }
                                }
                            }
                        }
                    }
                }
            }
            finally
            {
                // Remove the feed from the active set on every exit path (success,
                // exception, or cancellation) so a transient failure does not
                // permanently disable the feed. A subsequent fetch will retry it.
                lock (this)
                {
                    activeFeeds = activeFeeds.Remove(feed);
                }
            }
        }

        private LoadBatch GetCurrentBatch()
        {
            lock (this)
            {
                var batch = currentBatch;
                if (batch == null)
                {
                    // Begin a new batch.
                    batch = new LoadBatch(network, saveAndNotify, BatchStarted);
                    currentBatch = batch;
                }

                return batch;
            }
        }

        private void BatchStarted(LoadBatch batch)
        {
            lock (this)
            {
                if (batch == currentBatch)
                {
                    currentBatch = null;
                }
            }
        }

        /// <summary>
        /// Reports each of the replicator's decisions to the diagnostic event and to the
        /// caller's own collector, at most once however many times it is called. A handler
        /// that throws is isolated: the caller asked for facts, not for the handler.
        /// </summary>
        /// <remarks>
        /// The specification is the one declared to the replicator, reduced, so the diagnostic
        /// quotes what the replicator decided about rather than what the caller wrote.
        /// </remarks>
        private Action<Specification, ImmutableList<FeedDecision>> ReportOnce(DistributionOperation operation, Action<DistributionDiagnostic>? collectDiagnostic)
        {
            bool reported = false;
            return (specification, decisions) =>
            {
                if (reported)
                {
                    return;
                }
                reported = true;
                foreach (var decision in decisions)
                {
                    var diagnostic = new DistributionDiagnostic(operation, specification.ToDescriptiveString(), decision);
                    collectDiagnostic?.Invoke(diagnostic);
                    try
                    {
                        OnDistributionDiagnostic?.Invoke(diagnostic);
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "A distribution diagnostic handler threw.");
                    }
                }
            };
        }

        /// <summary>
        /// Throws if the replicator refused any feed for a structural reason, which no fact
        /// anyone later writes will change. The code decides, not the decision: a replicator
        /// can call a structural refusal reactive, and the code is the claim that can be checked.
        /// </summary>
        private static void ThrowIfStructurallyDenied(DistributionOperation operation, Specification specification, ImmutableList<FeedDecision> decisions)
        {
            var denials = decisions
                .Where(decision => decision.IsStructural)
                .Select(decision => new DistributionDiagnostic(operation, specification.ToDescriptiveString(), decision))
                .ToImmutableList();
            if (!denials.IsEmpty)
            {
                throw new DistributionDeniedException(denials);
            }
        }

        /// <summary>
        /// Waits for the feeds of a specification, declaring them if no settled declaration is
        /// cached.
        /// </summary>
        /// <remarks>
        /// Every caller of the same specification and given shares one declaration, so it is not
        /// made with the token of the caller that happened to come first. The token ends this
        /// caller's wait, and leaves the declaration for the others.
        /// </remarks>
        private Task<(ImmutableList<string> feeds, ImmutableList<FeedDecision> decisions)> GetFeedsFromCache(FactReferenceTuple givenTuple, Specification specification, CancellationToken cancellationToken)
        {
            return GetDeclaration(givenTuple, specification).OrCancelled(cancellationToken);
        }

        private Task<(ImmutableList<string> feeds, ImmutableList<FeedDecision> decisions)> GetDeclaration(FactReferenceTuple givenTuple, Specification specification)
        {
            lock (this)
            {
                var hash = IdentityUtilities.ComputeSpecificationHash(specification, givenTuple);
                if (feedsCache.TryGetValue(hash, out var cached))
                {
                    // A cancelled declaration is not a faulted one, and the network can cancel one
                    // itself, as a request that times out does. Serving either back would hand
                    // every later caller the same failure.
                    if (!cached.IsFaulted && !cached.IsCanceled && !IsUnsettled(cached))
                    {
                        return cached;
                    }
                    feedsCache = feedsCache.Remove(hash);
                }
                var feeds = network.Feeds(givenTuple, specification, CancellationToken.None);
                feedsCache = feedsCache.Add(hash, feeds);
                return feeds;
            }
        }

        /// <summary>
        /// Whether a completed declaration carries a decision other than authorized. The
        /// replicator decides per request, and a login, a later fact or a redeployed policy
        /// can change any of those answers, so such a declaration is made again rather than
        /// served from the cache.
        /// </summary>
        private static bool IsUnsettled(Task<(ImmutableList<string> feeds, ImmutableList<FeedDecision> decisions)> declaration)
        {
            return declaration.Status == TaskStatus.RanToCompletion &&
                declaration.Result.decisions.Any(decision => decision.Decision != DistributionDecision.Authorized);
        }

        /// <summary>
        /// Declares the feeds of a specification to the replicator again, after it has
        /// forgotten one of them. The cached feed list is evicted first, so a concurrent
        /// Fetch or Subscribe of the same specification waits for this declaration rather
        /// than reusing a feed the replicator no longer knows.
        /// </summary>
        private async Task RegisterFeedsAgain(FactReferenceTuple givenTuple, Specification specification, CancellationToken cancellationToken)
        {
            RemoveFeedsFromCache(givenTuple, specification);
            await GetFeedsFromCache(givenTuple, specification, cancellationToken).ConfigureAwait(false);
        }

        private void RemoveFeedsFromCache(FactReferenceTuple givenTuple, Specification specification)
        {
            var hash = IdentityUtilities.ComputeSpecificationHash(specification, givenTuple);
            lock (this)
            {
                feedsCache = feedsCache.Remove(hash);
            }
        }

        private void SetLoadStatus(bool isLoading, Exception? lastLoadError)
        {
            ChangeStatus(status => status.WithLoadStatus(isLoading, lastLoadError));
        }

        private void SetSaveStatus(bool isSaving, Exception? lastSaveError, int queueLength, int heldLength)
        {
            ChangeStatus(status => status.WithSaveStatus(isSaving, lastSaveError, queueLength, heldLength));
        }

        private void SetAuthenticationState(JinagaAuthenticationState authenticationState)
        {
            ChangeStatus(status => status.WithAuthenticationState(authenticationState));
        }

        /// <summary>
        /// Changes the status, and reports it to the application's handlers.
        /// </summary>
        /// <remarks>
        /// The handlers are application code, so they run outside the lock: otherwise every
        /// caller that needs the lock would wait for them, and on an STA thread that wait
        /// runs other UI work in the middle of the caller. They still receive one status at a
        /// time, in the order of the changes. A change made while a handler is running is
        /// queued, and the thread that is running the handler delivers it next.
        /// </remarks>
        private void ChangeStatus(Func<JinagaStatus, JinagaStatus> change)
        {
            lock (this)
            {
                status = change(status);
                undeliveredStatuses = undeliveredStatuses.Enqueue(status);
                if (deliveringStatuses)
                {
                    return;
                }
                deliveringStatuses = true;
            }

            ExceptionDispatchInfo? thrown = null;
            while (true)
            {
                JinagaStatus next;
                lock (this)
                {
                    if (undeliveredStatuses.IsEmpty)
                    {
                        deliveringStatuses = false;
                        break;
                    }
                    undeliveredStatuses = undeliveredStatuses.Dequeue(out next);
                }
                try
                {
                    OnStatusChanged?.Invoke(next);
                }
                catch (Exception ex)
                {
                    // Deliver the rest, which other threads are relying on this one to do,
                    // before the caller sees the exception.
                    thrown ??= ExceptionDispatchInfo.Capture(ex);
                }
            }
            thrown?.Throw();
        }
    }
}