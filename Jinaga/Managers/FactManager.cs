using Jinaga.Authorization;
using Jinaga.Cryptography;
using Jinaga.Facts;
using Jinaga.Observers;
using Jinaga.Products;
using Jinaga.Projections;
using Jinaga.Serialization;
using Jinaga.Services;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Jinaga.Managers
{
    class FactManager
    {
        /// <summary>
        /// The fact type of <see cref="User"/>, as the store records it.
        /// </summary>
        private const string UserFactType = UserFact.Type;

        private readonly IStore store;
        private readonly NetworkManager networkManager;
        private readonly ILoggerFactory loggerFactory;
        private readonly ObservableSource observableSource;
        private readonly PurgeManager purgeManager;
        private readonly QueueProcessor queueProcessor;

        private readonly AuthorizationEngine? authorizationEngine;
        private readonly User? authorizingUser;
        private readonly IIdentitySource? identitySource;

        private bool unloaded = false;
        private ImmutableList<TaskHandle> pendingTasks = ImmutableList<TaskHandle>.Empty;

        public FactManager(IStore store, NetworkManager networkManager, ImmutableList<Specification> purgeConditions, ILoggerFactory loggerFactory, int queueProcessingDelay)
            : this(store, networkManager, purgeConditions, loggerFactory, queueProcessingDelay, null, null, null)
        {
        }

        internal FactManager(IStore store, NetworkManager networkManager, ImmutableList<Specification> purgeConditions, ILoggerFactory loggerFactory, int queueProcessingDelay, AuthorizationEngine? authorizationEngine, User? authorizingUser, IIdentitySource? identitySource)
        {
            this.authorizationEngine = authorizationEngine;
            this.authorizingUser = authorizingUser;
            this.identitySource = identitySource;
            this.store = store;
            this.networkManager = networkManager;
            this.loggerFactory = loggerFactory;

            observableSource = new ObservableSource(store);
            purgeManager = new PurgeManager(store, purgeConditions);
            queueProcessor = new QueueProcessor(networkManager, loggerFactory, queueProcessingDelay);

            if (identitySource != null)
            {
                identitySource.OnCurrentUserChanged += CurrentUserChanged;
            }
        }

        /// <summary>
        /// Processes the queue again when the authenticated user changes, so that
        /// the facts held for a returning user upload without the application
        /// saving anything new.
        /// </summary>
        private void CurrentUserChanged(User? user)
        {
            if (unloaded)
            {
                return;
            }
            queueProcessor.ScheduleProcessing();
        }

        private SerializerCache serializerCache = SerializerCache.Empty;
        private DeserializerCache deserializerCache = DeserializerCache.Empty;
        private readonly ConditionalWeakTable<object, FactGraph> graphByFact = new ConditionalWeakTable<object, FactGraph>();
        private KeyPair? singleUseKeyPair;

        public async Task<(FactGraph graph, UserProfile profile)> Login(CancellationToken cancellationToken)
        {
            VerifyNotUnloaded();
            var (graph, profile) = await networkManager.Login(cancellationToken).ConfigureAwait(false);
            await store.Save(graph, false, cancellationToken).ConfigureAwait(false);
            return (graph, profile);
        }

        public async Task<FactGraph> BeginSingleUse()
        {
            VerifyNotUnloaded();
            var keyPair = KeyPair.Generate();

            // Generate a User fact. Derived through the same helper the authorization engine
            // uses to name a signer, so the principal the engine admits is this one.
            var user = UserFact.FromPublicKey(keyPair.PublicKey);
            var signature = keyPair.SignFact(user);
            var graph = FactGraph.Empty.Add(new FactEnvelope(user, ImmutableList.Create(signature)));
            await store.Save(graph, false, default).ConfigureAwait(false);
            singleUseKeyPair = keyPair;
            return graph;
        }

        public void EndSingleUse()
        {
            singleUseKeyPair = null;
        }

        public async Task Push(CancellationToken cancellationToken)
        {
            VerifyNotUnloaded();
            await queueProcessor.ProcessQueueNow(cancellationToken).ConfigureAwait(false);
        }

        public async Task<ImmutableList<Fact>> Save(FactGraph graph, CancellationToken cancellationToken)
        {
            VerifyNotUnloaded();
            await Authorize(graph, cancellationToken).ConfigureAwait(false);
            // The saver is read from the same object that supplies the upload
            // token, so the fact cannot be recorded against one user and sent
            // under another.
            var added = await SaveAndNotify(graph, true, identitySource?.CurrentUser?.publicKey, cancellationToken).ConfigureAwait(false);

            // Don't wait on the network manager if we have persistent storage.
            if (store.IsPersistent)
            {
                // Schedule processing with debouncing
                queueProcessor.ScheduleProcessing();
            }
            else
            {
                // For non-persistent storage, process immediately
                await networkManager.Save(cancellationToken).ConfigureAwait(false);
            }
            return added;
        }

        public async Task<ImmutableList<Fact>> SaveLocal(FactGraph graph, CancellationToken cancellationToken)
        {
            VerifyNotUnloaded();
            await Authorize(graph, cancellationToken).ConfigureAwait(false);
            return await SaveAndNotify(graph, false, null, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Saves a graph and notifies the observers of exactly the facts the store reports
        /// as added.
        /// </summary>
        /// <remarks>
        /// Every path that saves a graph for the observers passes through here, so the rule
        /// is written once. An inverse reads as though its fact were just inserted, which it
        /// can only do for a fact that was: a fact the store already held is not notified
        /// again, and a predecessor the save added is notified although whoever handed over
        /// the graph did not name it.
        /// </remarks>
        /// <param name="graph">The facts to save, with their predecessors</param>
        /// <param name="queue">Whether the facts are to be queued for upload</param>
        /// <param name="savedBy">The public key of the user who saved them, or null</param>
        /// <returns>The facts the store added</returns>
        public async Task<ImmutableList<Fact>> SaveAndNotify(FactGraph graph, bool queue, string? savedBy, CancellationToken cancellationToken)
        {
            var added = await store.Save(graph, queue, savedBy, cancellationToken).ConfigureAwait(false);
            await observableSource.Notify(graph, added, cancellationToken).ConfigureAwait(false);
            await purgeManager.TriggerPurge(added, cancellationToken).ConfigureAwait(false);
            return added;
        }

        /// <summary>
        /// Refuses the graph if the configured rules do not permit the user to author it.
        ///
        /// Runs before the store saves anything, so a refused graph leaves no fact, no queue
        /// entry and no saver behind. Only a client built by <c>Jinaga.UnitTest</c> is given an
        /// engine; every other client has none and leaves authorization to the replicator.
        /// Every save is checked as the one user that client fixed, and as the holder of every
        /// key that signed a fact the graph is introducing, which is how a replicator decides.
        /// So a fact a <c>SingleUse</c> principal signed is accepted when a rule admits the
        /// principal, and a client with no user and an unsigned fact satisfies no rule that
        /// names a user.
        /// </summary>
        private async Task Authorize(FactGraph graph, CancellationToken cancellationToken)
        {
            if (authorizationEngine == null)
            {
                return;
            }

            // Serialized through the same path as any other fact, so the reference matches what
            // a rule's specification produces when it projects a user. Computing it another way
            // would risk two hashes for one user, which reads as an authorization failure.
            var userReference = authorizingUser == null
                ? null
                : Serialize(authorizingUser).Last;

            await authorizationEngine
                .Authorize(graph, userReference, cancellationToken)
                .ConfigureAwait(false);
        }

        /// <returns>Whether the replicator answered every feed authorized</returns>
        public async Task<bool> Fetch(FactReferenceTuple givenTuple, Specification specification, DistributionOperation operation, CancellationToken cancellationToken)
        {
            VerifyNotUnloaded();
            return await networkManager.Fetch(givenTuple, specification, operation, null, false, cancellationToken).ConfigureAwait(false);
        }

        /// <returns>The feeds subscribed to, and whether the replicator answered every one authorized</returns>
        public async Task<(ImmutableList<string> feeds, bool allAuthorized)> Subscribe(FactReferenceTuple givenTuple, Specification specification, CancellationToken cancellationToken)
        {
            VerifyNotUnloaded();
            return await networkManager.Subscribe(givenTuple, specification, cancellationToken).ConfigureAwait(false);
        }

        public void Unsubscribe(ImmutableList<string> feeds)
        {
            networkManager.Unsubscribe(feeds);
        }

        public async Task<ImmutableList<ProjectedResult>> Read(FactReferenceTuple givenTuple, Specification specification, Type type, IWatchContext? watchContext, CancellationToken cancellationToken)
        {
            var products = await store.Read(givenTuple, specification, cancellationToken).ConfigureAwait(false);
            if (products.Count == 0)
            {
                return ImmutableList<ProjectedResult>.Empty;
            }
            var references = products
                .SelectMany(product => product.GetFactReferences())
                .ToImmutableList();
            var graph = await store.Load(references, cancellationToken).ConfigureAwait(false);
            var datesLearned = await LoadDatesLearned(specification.Projection, references, cancellationToken).ConfigureAwait(false);
            var signingSavers = await LoadSavers(specification.Projection, references, cancellationToken).ConfigureAwait(false);
            return DeserializeProductsFromGraph(graph, specification.Projection, products, type, "", watchContext, datesLearned, signingSavers);
        }

        public async Task<ImmutableList<Product>> Query(FactReferenceTuple givenTuple, Specification specification, Action<DistributionDiagnostic>? collectDiagnostic, bool throwOnStructuralDenial, CancellationToken cancellationToken)
        {
            VerifyNotUnloaded();
            CheckCompliance(specification);
            await networkManager.Fetch(givenTuple, specification, DistributionOperation.Query, collectDiagnostic, throwOnStructuralDenial, cancellationToken).ConfigureAwait(false);
            return await store.Read(givenTuple, specification, cancellationToken).ConfigureAwait(false);
        }

        public async Task<ImmutableList<Product>> QueryLocal(FactReferenceTuple givenTuple, Specification specification, CancellationToken cancellationToken)
        {
            return await store.Read(givenTuple, specification, cancellationToken).ConfigureAwait(false);
        }

        public async Task<ImmutableList<ProjectedResult>> ComputeProjections(
            Projection projection,
            ImmutableList<Product> products,
            Type type,
            IWatchContext? watchContext,
            string path,
            CancellationToken cancellationToken)
        {
            var references = Projector.GetFactReferences(projection, products);
            var graph = await store.Load(references, cancellationToken).ConfigureAwait(false);
            var datesLearned = await LoadDatesLearned(projection, references, cancellationToken).ConfigureAwait(false);
            var signingSavers = await LoadSavers(projection, references, cancellationToken).ConfigureAwait(false);
            return DeserializeProductsFromGraph(graph, projection, products, type, path, watchContext, datesLearned, signingSavers);
        }

        /// <summary>
        /// Asks the store when it learned the projected facts, but only when the projection
        /// reads that date. Every other specification pays nothing for it.
        /// </summary>
        private async Task<ImmutableDictionary<FactReference, DateTime>?> LoadDatesLearned(
            Projection projection,
            ImmutableList<FactReference> references,
            CancellationToken cancellationToken)
        {
            if (!Projector.ProjectsDateLearned(projection))
            {
                return null;
            }
            return await store.LoadDatesLearned(references, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// The savers of each projected fact, but only when the projection reads signers.
        /// Every other specification pays nothing for it.
        ///
        /// A client signs nothing. The replicator signs on upload, and a signature for a fact
        /// this replica already holds is never fetched again, so the saver relation is the
        /// only thing attributing a fact this device has just created. It is read exactly as
        /// the store holds it, without asking what the authorization rules would decide,
        /// because provenance neither matches nor authorizes. The rules keep their own use in
        /// <c>Authorize</c>, which refuses a save the logged-in user may not make; that
        /// decision and this one no longer share an evaluation.
        ///
        /// Savers of a <c>Jinaga.User</c> are not counted. A replicator stores a user with no
        /// signatures, and a user who introduced another user asserted nothing about them.
        /// </summary>
        private async Task<ImmutableDictionary<FactReference, ImmutableList<string>>?> LoadSavers(
            Projection projection,
            ImmutableList<FactReference> references,
            CancellationToken cancellationToken)
        {
            if (!Projector.ProjectsSigners(projection))
            {
                return null;
            }
            var savers = await store.LoadSavers(references, cancellationToken).ConfigureAwait(false);
            if (savers.IsEmpty)
            {
                return null;
            }

            var builder = ImmutableDictionary.CreateBuilder<FactReference, ImmutableList<string>>();
            foreach (var pair in savers)
            {
                if (pair.Key.Type == UserFactType || pair.Value.IsEmpty)
                {
                    continue;
                }
                // Ordered so that a projection reports the same signers on every run.
                builder[pair.Key] = pair.Value
                    .OrderBy(key => key, StringComparer.Ordinal)
                    .ToImmutableList();
            }
            return builder.ToImmutable();
        }

        /// <summary>
        /// Serializes a fact and its predecessors.
        /// </summary>
        /// <remarks>
        /// This takes no lock, so that it never waits for a deserialization on another
        /// thread. An application hashes facts on its UI thread, and on an STA thread a
        /// wait for a lock pumps messages, which runs other UI work in the middle of the
        /// caller. The collector belongs to this call, the caches are immutable, and
        /// graphByFact is thread-safe.
        /// </remarks>
        public FactGraph Serialize(object prototype)
        {
            var cacheBefore = Volatile.Read(ref serializerCache);
            var collector = new Collector(cacheBefore, graphByFact, singleUseKeyPair);
            collector.Serialize(prototype);
            // If another thread has replaced the cache, keep the one it wrote. A serializer
            // that is missing from it is compiled again the next time it is needed.
            Interlocked.CompareExchange(ref serializerCache, collector.SerializerCache, cacheBefore);
            return collector.Graph;
        }

        /// <summary>
        /// Deserializes a fact and its predecessors.
        /// </summary>
        /// <remarks>
        /// This takes no lock, for the reason <see cref="Serialize"/> takes none. It also runs
        /// the constructors of the application's types, so a lock would make one thread wait
        /// for application code on another. The emitter belongs to this call.
        /// </remarks>
        public TFact Deserialize<TFact>(FactGraph graph, FactReference reference)
        {
            var cacheBefore = Volatile.Read(ref deserializerCache);
            var emitter = new Emitter(graph, cacheBefore, graphByFact);
            var fact = emitter.Deserialize<TFact>(reference);
            // As in Serialize, a deserializer that loses this race is compiled again.
            Interlocked.CompareExchange(ref deserializerCache, emitter.DeserializerCache, cacheBefore);
            return fact;
        }

        /// <summary>
        /// Deserializes the projection of each product.
        /// </summary>
        /// <remarks>
        /// This takes no lock, as in <see cref="Deserialize"/>. A projection that registers
        /// handlers with the watch context does so under the observer's own lock.
        /// </remarks>
        public ImmutableList<ProjectedResult> DeserializeProductsFromGraph(
            FactGraph graph,
            Projection projection,
            ImmutableList<Product> products,
            Type type,
            string path,
            IWatchContext? watchContext,
            ImmutableDictionary<FactReference, DateTime>? datesLearned = null,
            ImmutableDictionary<FactReference, ImmutableList<string>>? signingSavers = null)
        {
            var cacheBefore = Volatile.Read(ref deserializerCache);
            var emitter = new Emitter(graph, cacheBefore, graphByFact, watchContext, datesLearned, signingSavers);
            ImmutableList<ProjectedResult> results = Deserializer.Deserialize(emitter, projection, type, products, path);
            Interlocked.CompareExchange(ref deserializerCache, emitter.DeserializerCache, cacheBefore);
            return results;
        }

        public IObserver StartObserver(FactReferenceTuple givenTuple, Specification specification, Func<object, Task<Func<Task>>> onAdded, bool keepAlive)
        {
            VerifyNotUnloaded();
            CheckCompliance(specification);
            var observer = new Observer(specification, givenTuple, this, onAdded, loggerFactory);
            observer.Start(keepAlive);
            return observer;
        }

        public IObserver StartObserverLocal(FactReferenceTuple givenTuple, Specification specification, Func<object, Task<Func<Task>>> onAdded)
        {
            VerifyNotUnloaded();
            CheckCompliance(specification);
            var observer = new ObserverLocal(specification, givenTuple, this, onAdded, loggerFactory);
            observer.Start();
            return observer;
        }

        public SpecificationListener AddSpecificationListener(Specification specification, Func<ImmutableList<Product>, CancellationToken, Task> onResult)
        {
            return observableSource.AddSpecificationListener(specification, onResult);
        }

        public void RemoveSpecificationListener(SpecificationListener listener)
        {
            observableSource.RemoveSpecificationListener(listener);
        }

        /// <summary>
        /// Listens for the rows one exact inverse reports when a fact is saved.
        /// </summary>
        /// <remarks>
        /// The read is shared by every listener on the same inverse and givens, so the
        /// listener numbers its own: <paramref name="beginRead"/> is called for each of them
        /// before the read touches the store, <paramref name="onResult"/> receives the number
        /// its own listener was given, and <paramref name="endRead"/> runs whether the read
        /// threw, a handler threw, or the result held no rows.
        /// </remarks>
        public InverseListener AddInverseListener(
            Specification inverse,
            FactReferenceTuple givens,
            Func<long> beginRead,
            Func<ImmutableList<Product>, long, CancellationToken, Task> onResult,
            Action<long> endRead)
        {
            return observableSource.AddInverseListener(inverse, givens, beginRead, onResult, endRead);
        }

        public void RemoveInverseListener(InverseListener listener)
        {
            observableSource.RemoveInverseListener(listener);
        }

        public FactListener AddFactListener(FactReference reference, Func<CancellationToken, Task> onSaved)
        {
            return observableSource.AddFactListener(reference, onSaved);
        }

        public void RemoveFactListener(FactListener listener)
        {
            observableSource.RemoveFactListener(listener);
        }

        public Task<DateTime?> GetMruDate(string specificationHash)
        {
            return store.GetMruDate(specificationHash);
        }

        public Task SetMruDate(string specificationHash, DateTime mruDate)
        {
            return store.SetMruDate(specificationHash, mruDate);
        }

        internal async Task Purge()
        {
            await purgeManager.Purge().ConfigureAwait(false);
        }

        public async Task Unload()
        {
            VerifyNotUnloaded();
            if (identitySource != null)
            {
                identitySource.OnCurrentUserChanged -= CurrentUserChanged;
            }
            // Stop the feeds before the queue is sent, so the client takes in no more facts
            // while it is being unloaded. An observer that is still running never releases
            // its feed, so this is the only thing that closes its stream.
            networkManager.StopAllFeeds();
            await queueProcessor.ProcessQueueNow(default).ConfigureAwait(false);
            await queueProcessor.DisposeAsync().ConfigureAwait(false);
            unloaded = true;
            var freezePendingTasks = pendingTasks;
            if (freezePendingTasks.Count > 0)
            {
                await Task.WhenAll(freezePendingTasks
                    .Select(handle => handle.Task)
                );
            }
        }

        private void CheckCompliance(Specification specification)
        {
            purgeManager.CheckCompliance(specification);
        }

        private void AddBackgroundTask(TaskHandle handle)
        {
            lock (this)
            {
                pendingTasks = pendingTasks.Add(handle);
            }
        }

        private void RemoveBackgroundTask(TaskHandle handle)
        {
            lock (this)
            {
                pendingTasks = pendingTasks.Remove(handle);
            }
        }

        private void VerifyNotUnloaded()
        {
            if (unloaded)
            {
                throw new InvalidOperationException("Use of a JinagaClient after calling Unload.");
            }
        }
    }
}
