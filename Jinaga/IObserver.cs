using System.Threading;
using System.Threading.Tasks;

namespace Jinaga
{
    /// <summary>
    /// Continues to respond to new facts after Watch.
    /// Control the operation of the observer.
    /// </summary>
    public interface IObserver
    {
        /// <summary>
        /// True if a load of this specification and given has completed on this device
        /// before, so the results are this specification's answer. False if none has, so an
        /// empty result means not yet loaded rather than nothing to show.
        /// </summary>
        /// <remarks>
        /// Completes once the rows in local storage have been delivered, whichever value it
        /// has, so facts the device already holds appear before the replicator answers.
        /// A load in which the replicator did not authorize every feed is not recorded, and
        /// neither is one that faults. Neither removes the record of an earlier load, so
        /// once a load has been recorded this stays true on this device.
        /// </remarks>
        Task<bool> Cached { get; }
        /// <summary>
        /// Resolved when results are loaded from the remote replicator.
        /// </summary>
        /// <remarks>
        /// Cancelled if the client is disposed while <see cref="JinagaClient.Subscribe"/> is
        /// still loading, so awaiting it throws an <see cref="System.OperationCanceledException"/>.
        /// The load did not finish, so an empty result is not an answer.
        /// </remarks>
        Task Loaded { get; }

        /// <summary>
        /// Check the replicator for new facts.
        /// </summary>
        /// <param name="cancellationToken">To cancel the operation</param>
        /// <returns>Resolved when the results have been updated</returns>
        Task Refresh(CancellationToken? cancellationToken = null);
        /// <summary>
        /// Stop updating results.
        /// Call this when unloading a view model.
        /// </summary>
        /// <remarks>
        /// Can be called at any time, including while results are loading, and more than once.
        /// A fact saved after this returns calls no added handler. A row that another thread is
        /// already delivering is not interrupted, so its handler can still run. If results were still loading, <see cref="Cached"/> and
        /// <see cref="Loaded"/> complete without a fault.
        /// </remarks>
        void Stop();
    }
}