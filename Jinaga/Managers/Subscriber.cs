using System;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jinaga.Facts;
using Jinaga.Http;
using Jinaga.Services;
using Microsoft.Extensions.Logging;

namespace Jinaga.Managers
{
    class Subscriber
    {
        private string feed;
        private INetwork network;
        private IStore store;
        private readonly ILogger logger;
        private Func<FactGraph, CancellationToken, Task> saveAndNotify;
        private readonly Func<CancellationToken, Task>? registerFeedAgain;

        private int refCount = 0;
        private string bookmark = string.Empty;
        private bool resolved = false;

        /// <summary>
        /// Guards <see cref="resolved"/>, <see cref="firstResponse"/> and
        /// <see cref="waiters"/>, which callers and the stream's callbacks change together.
        /// </summary>
        private readonly object firstResponseGate = new object();

        /// <summary>
        /// Settled by the stream's first response. An error before it faults the callers
        /// waiting at that moment and replaces this, so that a later caller waits for the
        /// response of the stream that is opened next rather than for an error that is over.
        /// It exists from construction, so that a caller which arrives while another is still
        /// starting the feed waits for the same first response rather than for nothing.
        /// </summary>
        private TaskCompletionSource<bool> firstResponse =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// How many callers an error before the first response would fault. A feed the
        /// replicator permits only while a condition holds is opened for a caller that does
        /// not wait for a first response, so an error on it has nobody to fault. A caller
        /// that does wait is counted by <see cref="FirstResponse"/>, until it stops waiting.
        /// </summary>
        private int waiters = 0;

        /// <summary>
        /// Whether the feed was released because its client was unloaded, which leaves no
        /// stream to answer a first response and no caller who will open one.
        /// </summary>
        private bool abandoned = false;

        /// <summary>
        /// Guards <see cref="stopped"/>, <see cref="cancellationTokenSource"/> and
        /// <see cref="timer"/>, so that a refresh which is under way when the subscriber stops
        /// leaves no connection behind it.
        /// </summary>
        private readonly object connectionGate = new object();
        private bool stopped = false;
        private CancellationTokenSource? cancellationTokenSource;
        private Timer? timer;
        private int reconnectAttempt = 0;
        private int registering = 0;

        private readonly TimeSpan reconnectInitialDelay;
        private readonly TimeSpan reconnectMaxDelay;
        private readonly TimeSpan refreshInterval;

        public Subscriber(string feed, INetwork network, IStore store, ILogger logger, Func<FactGraph, CancellationToken, Task> saveAndNotify,
            Func<CancellationToken, Task>? registerFeedAgain = null,
            TimeSpan? reconnectInitialDelay = null, TimeSpan? reconnectMaxDelay = null,
            TimeSpan? refreshInterval = null)
        {
            this.feed = feed;
            this.network = network;
            this.store = store;
            this.logger = logger;
            this.saveAndNotify = saveAndNotify;
            this.registerFeedAgain = registerFeedAgain;
            this.reconnectInitialDelay = reconnectInitialDelay ?? TimeSpan.FromSeconds(1);
            this.reconnectMaxDelay = reconnectMaxDelay ?? TimeSpan.FromSeconds(30);
            this.refreshInterval = refreshInterval ?? TimeSpan.FromMinutes(4);
        }

        public bool AddRef()
        {
            return Interlocked.Increment(ref refCount) == 1;
        }

        public bool Release()
        {
            return Interlocked.Decrement(ref refCount) == 0;
        }

        /// <summary>
        /// Opens the feed's stream, and waits for its first response when one is expected.
        /// </summary>
        /// <param name="waitForFirstResponse">
        /// Whether a first response is expected. A replicator that permits a feed only while a
        /// condition holds answers the declaration, then holds the stream open and sends
        /// nothing until a fact satisfies the condition, so that stream has no first response
        /// to wait for. It also has nobody to fault: an error before its first response takes
        /// the path a later error takes, reconnecting with backoff and declaring the feed again
        /// if the replicator has forgotten it.
        /// </param>
        /// <param name="cancellationToken">
        /// Ends this caller's wait. The stream is opened all the same, because another caller
        /// may already be counting on this one to open it. Releasing the feed closes it.
        /// </param>
        public async Task Start(bool waitForFirstResponse = true, CancellationToken cancellationToken = default)
        {
            bookmark = await store.LoadBookmark(feed);

            // Start waiting before the stream opens, because the stream can report an error
            // before Connect returns, and that error belongs to this caller.
            var response = waitForFirstResponse ? FirstResponse(cancellationToken) : Task.CompletedTask;

            // Open the connection before returning, rather than leaving it to the first tick
            // of the refresh timer. A caller that does not wait for a first response would
            // otherwise return before the stream exists, so the feed would not yet be
            // subscribed when the load completed, and a Stop that followed would find no
            // token to cancel and leave the stream the queued tick then opened.
            Connect();

            // Refresh the connection, every 4 minutes by default.
            lock (connectionGate)
            {
                if (!stopped)
                {
                    timer = new Timer(_ =>
                    {
                        logger.LogInformation("Refreshing connection to feed");
                        Connect();
                    }, null, refreshInterval, refreshInterval);
                }
            }

            // Wait for the connection to be established.
            await response.ConfigureAwait(false);
        }

        /// <summary>
        /// Waits for the stream's first response, for a caller that needs one from a feed
        /// another caller has already started.
        /// </summary>
        /// <remarks>
        /// The replicator decides per request, so a feed it answered <c>Reactive</c> for one
        /// caller it can answer <c>Authorized</c> for the next, once a fact has granted
        /// access. That feed's stream is already open and is not opened again, so this is how
        /// the later caller waits for the response the earlier one did not: the same first
        /// response, not the next one. From here an error before it has a caller to fault.
        /// </remarks>
        /// <param name="cancellationToken">Ends this caller's wait, and no other caller's</param>
        public async Task FirstResponse(CancellationToken cancellationToken = default)
        {
            TaskCompletionSource<bool> awaited;
            lock (firstResponseGate)
            {
                if (abandoned)
                {
                    throw new OperationCanceledException(AbandonedMessage);
                }
                waiters++;
                awaited = firstResponse;
            }
            try
            {
                await awaited.Task.OrCancelled(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                lock (firstResponseGate)
                {
                    // An error that faulted these waiters has already counted them out.
                    if (awaited == firstResponse)
                    {
                        waiters--;
                    }
                }
            }
        }

        private void Connect()
        {
            try
            {
                var next = new CancellationTokenSource();
                CancellationTokenSource? previous;
                lock (connectionGate)
                {
                    if (stopped)
                    {
                        return;
                    }
                    previous = cancellationTokenSource;
                    cancellationTokenSource = next;
                }
                // A stop from here on cancels the next connection, even before it is opened.
                previous?.Cancel();
                ConnectToFeed(next.Token);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error connecting to feed");
            }
        }

        /// <summary>
        /// Stops the subscriber and ends every wait for a first response, for a client that
        /// is being unloaded.
        /// </summary>
        /// <remarks>
        /// <see cref="Stop"/> on its own leaves a caller waiting on
        /// <see cref="FirstResponse"/> with nothing that can answer it: the stream is
        /// cancelled, and no other caller is left to open one. A release ends such a wait
        /// through the caller's own token, which an unload does not cancel, so the wait is
        /// ended here instead. A caller that arrives afterwards is refused for the same
        /// reason, rather than waiting for a response that can never arrive.
        /// </remarks>
        public void StopAndEndWaits()
        {
            Stop();
            lock (firstResponseGate)
            {
                abandoned = true;
            }
            // A caller that arrives from here on is refused above, so this faults the ones
            // that were already waiting and nobody else.
            FaultWaiters(new OperationCanceledException(AbandonedMessage));
        }

        private const string AbandonedMessage =
            "The feed was released because the client was unloaded.";

        public void Stop()
        {
            CancellationTokenSource? current;
            lock (connectionGate)
            {
                stopped = true;
                timer?.Dispose();
                timer = null;
                current = cancellationTokenSource;
                cancellationTokenSource = null;
            }
            current?.Cancel();
        }

        private void ConnectToFeed(CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                // The connection this token belongs to was cancelled between Connect choosing
                // it and this call, by a refresh or by a stop. Opening its stream now would
                // reach the replicator for a connection that is already over.
                return;
            }

            network.StreamFeed(feed, bookmark, cancellationToken, async (factReferences, newBookmark) =>
            {
                logger.LogInformation("Subscribe received {count} facts", factReferences.Count);

                // A successful response means the connection is healthy again.
                Interlocked.Exchange(ref reconnectAttempt, 0);

                // Load the facts that I don't already have.
                var knownFactReferences = await store.ListKnown(factReferences).ConfigureAwait(false);
                var unknownFactReferences = factReferences.RemoveRange(knownFactReferences);
                if (unknownFactReferences.Any())
                {
                    var factGraph = await network.Load(factReferences, cancellationToken);
                    // The feed names the facts it has reached, which includes facts this
                    // store already holds, and the graph it answers with carries their
                    // predecessors, which the feed did not name. Neither set is the set of
                    // facts the save adds, so the save decides what is notified.
                    await saveAndNotify(factGraph, cancellationToken).ConfigureAwait(false);
                    await store.SaveBookmark(feed, newBookmark).ConfigureAwait(false);
                    bookmark = newBookmark;
                }
                else
                {
                    await store.SaveBookmark(feed, newBookmark).ConfigureAwait(false);
                    bookmark = newBookmark;
                }

                // The first response settles the wait whether or not anybody was waiting when
                // the stream opened, so that a caller which starts waiting later is answered
                // by the response that has already arrived.
                lock (firstResponseGate)
                {
                    resolved = true;
                    firstResponse.TrySetResult(true);
                }
            }, ex =>
            {
                if (FaultWaiters(ex))
                {
                    // The feed can have other callers, who did not wait and are still
                    // subscribed, so the stream is opened again for them. When the callers
                    // that faulted were the only ones, they stop this subscriber, and that
                    // cancels the reconnect. If the replicator has forgotten the feed, the
                    // reconnect reports it again, and with nobody waiting it is declared then.
                    logger.LogWarning(ex, "Error on feed stream before its first response. Scheduling reconnect.");
                    ScheduleReconnect(cancellationToken);
                }
                else if (ex is FeedNotFoundException && registerFeedAgain != null)
                {
                    // The replicator no longer holds this feed, so reconnecting to the same
                    // hash cannot succeed however long we back off. Ask the owner of the feed
                    // to declare it again, which restores the same hash.
                    logger.LogWarning(ex, "The replicator does not know this feed. Registering it again.");
                    RegisterAgainAndReconnect(cancellationToken);
                }
                else
                {
                    // Nobody is waiting for a first response, so this is a dropped connection on
                    // a stream that callers still hold. Rather than waiting for the ~4 minute refresh
                    // timer, reconnect promptly with an exponential backoff.
                    logger.LogWarning(ex, "Error on feed stream. Scheduling reconnect.");
                    ScheduleReconnect(cancellationToken);
                }
            });
        }

        /// <summary>
        /// Faults the callers waiting for the first response, if it has not arrived and there
        /// are any, and leaves a new wait for the callers that come after them.
        /// </summary>
        /// <returns>Whether there was a caller to fault</returns>
        private bool FaultWaiters(Exception ex)
        {
            lock (firstResponseGate)
            {
                if (resolved || waiters == 0)
                {
                    return false;
                }

                var faulted = firstResponse;
                firstResponse = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                waiters = 0;
                faulted.TrySetException(ex);
                return true;
            }
        }

        private void RegisterAgainAndReconnect(CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            // Every backoff tick on a forgotten feed reports the same loss. One registration
            // answers all of them, so the ones that arrive while it is in flight are dropped
            // rather than turned into a storm of declarations.
            if (Interlocked.CompareExchange(ref registering, 1, 0) != 0)
            {
                return;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    try
                    {
                        await registerFeedAgain!(cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        // The connection this declaration belongs to was cancelled, either by the
                        // refresh timer or by a stop. Its reconnect belongs to whatever cancelled
                        // it, so this is not an error.
                        return;
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "Error declaring the feed to the replicator again.");
                    }
                }
                finally
                {
                    // Clear the gate before reconnecting, so a stream that reports the feed
                    // lost again is answered by a new declaration rather than dropped.
                    Interlocked.Exchange(ref registering, 0);
                }

                // Reconnect through the same backoff as any other failure. The feed's hash is
                // a function of its definition, so the declaration restored the same hash and
                // the stream resumes from the bookmark it stopped at.
                ScheduleReconnect(cancellationToken);
            });
        }

        private void ScheduleReconnect(CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            int attempt = Interlocked.Increment(ref reconnectAttempt);
            var delay = TimeSpanFromBackoff(attempt);

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                    if (!cancellationToken.IsCancellationRequested)
                    {
                        ConnectToFeed(cancellationToken);
                    }
                }
                catch (TaskCanceledException)
                {
                    // The subscriber was stopped while waiting to reconnect.
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Error reconnecting to feed");
                }
            }, cancellationToken);
        }

        private TimeSpan TimeSpanFromBackoff(int attempt)
        {
            double factor = Math.Pow(2, Math.Max(0, attempt - 1));
            double milliseconds = Math.Min(reconnectInitialDelay.TotalMilliseconds * factor, reconnectMaxDelay.TotalMilliseconds);
            return TimeSpan.FromMilliseconds(milliseconds);
        }
    }
}