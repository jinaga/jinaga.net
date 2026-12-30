using Jinaga.Facts;
using Jinaga.Managers;
using Jinaga.Projections;
using Microsoft.Extensions.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Jinaga.Observers
{

    class Observer : ObserverLocal
    {
        internal Observer(Specification specification, FactReferenceTuple givenTuple, FactManager factManager, Func<object, Task<Func<Task>>> onAdded, ILoggerFactory loggerFactory) :
            base(specification, givenTuple, factManager, onAdded, loggerFactory)
        {
        }

        internal void Start(bool keepAlive)
        {
            logger.LogInformation("Observer starting for {Specification}", specification.ToDescriptiveString());

            // Capture the synchronization context so that notifications
            // can be executed on the same thread.
            synchronizationContext = SynchronizationContext.Current;

            var cancellationToken = cancelInitialize.Token;
            cachedTask = Task.Run(async () =>
                await ReadFromStore(cancellationToken).ConfigureAwait(false));
            loadedTask = Task.Run(async () =>
            {
                // The record of an earlier load is read before the fetch records this
                // one, so Cached reports the state the observer started in.
                await cachedTask.ConfigureAwait(false);
                try
                {
                    await FetchFromNetwork(keepAlive, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsStopped)
                {
                    logger.LogInformation(ex, "Observer stopped while loading {Specification}", specification.ToDescriptiveString());
                }
            });
        }

        /// <summary>
        /// Whether a load of this specification and given has completed on this store
        /// before, which is what the store's most-recently-used date records.
        /// </summary>
        protected override async Task<bool> HasLoadedBefore()
        {
            DateTime? mruDate = await factManager.GetMruDate(specificationHash).ConfigureAwait(false);
            return mruDate != null;
        }

        public override async Task Refresh(CancellationToken? cancellationToken = null)
        {
            if (!loadedTask?.IsCompleted ?? false)
            {
                return;
            }
            
            if (cancellationToken != null)
            {
                await FetchFromNetwork(false, cancellationToken.Value).ConfigureAwait(false);
            }
            else
            {
                using var source = new CancellationTokenSource();
                await FetchFromNetwork(false, source.Token).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Fetches from the replicator and records the load, so that the next observer of
        /// this specification and given reports <see cref="IObserver.Cached"/> as true.
        /// </summary>
        /// <remarks>
        /// The store has already been read, by <see cref="ObserverLocal.ReadFromStore"/>,
        /// and the inverse listeners it registered deliver whatever the fetch saves, so
        /// there is nothing to read again here.
        ///
        /// The load is recorded only when the replicator answered every feed
        /// <see cref="DistributionDecision.Authorized"/>. A feed answered
        /// <see cref="DistributionDecision.Reactive"/> or
        /// <see cref="DistributionDecision.Denied"/> sent none of its facts, so an empty
        /// result behind one is not this specification's answer. A fetch that faults
        /// records nothing either, so the next load reports false.
        /// </remarks>
        private async Task FetchFromNetwork(bool keepAlive, CancellationToken cancellationToken)
        {
            bool allAuthorized = await Fetch(cancellationToken, keepAlive).ConfigureAwait(false);
            if (allAuthorized)
            {
                await factManager.SetMruDate(specificationHash, DateTime.UtcNow).ConfigureAwait(false);
            }
        }

        /// <returns>Whether the replicator answered every feed authorized</returns>
        private async Task<bool> Fetch(CancellationToken cancellationToken, bool keepAlive)
        {
            if (keepAlive)
            {
                var (feeds, allAuthorized) = await factManager.Subscribe(givenTuple, specification, cancellationToken);
                if (!TryHoldFeeds(feeds))
                {
                    // The observer stopped while it was subscribing, so Stop has already
                    // released what it held, and these are left for this task to release.
                    factManager.Unsubscribe(feeds);
                    return false;
                }
                return allAuthorized;
            }
            else
            {
                return await factManager.Fetch(givenTuple, specification, DistributionOperation.Watch, cancellationToken);
            }
        }
    }
}
