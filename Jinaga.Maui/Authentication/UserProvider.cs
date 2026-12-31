using System.Collections.Immutable;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging;

namespace Jinaga.Maui.Authentication;

/// <summary>
/// Manage user state within an application. Register the UserProvider
/// as a singleton in the service collection. Inject the UserProvider
/// into the application components that need to set or know the current user.
/// </summary>
public class UserProvider
{
    private readonly ILogger<UserProvider> logger;

    /// <summary>
    /// Create a new UserProvider.
    /// </summary>
    /// <param name="logger">A logger that will receive error messages</param>
    public UserProvider(ILogger<UserProvider> logger)
    {
        this.logger = logger;
    }

    // Guards the fields of this provider and of its handlers. It is never held while a
    // handler runs. It is pulsed when a handler stops running.
    private readonly object syncRoot = new object();
    private User? user;
    // Changes with every call to SetUser and ClearUser.
    private long userVersion = 0;
    private ImmutableList<Handler> handlers = ImmutableList<Handler>.Empty;

    // How many handlers the current thread is in the middle of, counting those of every
    // provider. A count for each provider would let a handler of one wait for a handler of
    // another, and two such handlers could wait for each other.
    [ThreadStatic]
    private static int runningOnThisThread;

    /// <summary>
    /// Save the handler so that it can be removed from the user provider.
    /// </summary>
    public class Handler
    {
        internal Func<User, Action> WithUser { get; }

        /// <summary>Whether the handler has been added and not yet removed.</summary>
        internal bool Registered { get; set; } = true;
        /// <summary>Whether a thread is responsible for bringing this handler up to date.</summary>
        internal bool Running { get; set; }
        /// <summary>The user version that the handler last ran for.</summary>
        internal long AppliedVersion { get; set; } = -1;
        /// <summary>Cleans up the last run, or null if there is nothing to clean up.</summary>
        internal Action? Clear { get; set; }

        internal Handler(Func<User, Action> withUser)
        {
            WithUser = withUser;
        }
    }

    /// <summary>
    /// Change the current user. Typically this is called after the user
    /// has been authenticated. Every handler is cleaned up for the previous
    /// user and called for the current one before this returns.
    /// </summary>
    /// <remarks>
    /// The handlers are called on this thread, except that one already running on another
    /// thread is brought up to date there. This waits for that, unless it was itself
    /// called from a handler.
    ///
    /// If another thread changes the user at the same time, the handlers are brought up to
    /// date with the latest user, and may never be called for the one it replaced.
    ///
    /// This cleans up every handler before it calls any for the new user. A handler that is
    /// already running on another thread, or that is added during the cleanup, does not wait
    /// for that. It can be called for the new user while other handlers are still being
    /// cleaned up for the previous one, so handlers that share state should not rely on the
    /// order. Calling <see cref="ClearUser"/> first, and waiting for it to return, avoids this.
    /// </remarks>
    /// <param name="user">The authenticated user</param>
    public void SetUser(User user)
    {
        ChangeUser(user);
    }

    /// <summary>
    /// Clear the current user. This is typically called when the user
    /// logs out. Every handler is cleaned up before this returns, as
    /// described in <see cref="SetUser"/>.
    /// </summary>
    public void ClearUser()
    {
        ChangeUser(null);
    }

    /// <summary>
    /// Register a handler that will be called when the user changes.
    /// The handler should return an action that will clean up any
    /// operations performed by the handler.
    /// </summary>
    /// <remarks>
    /// If there is a current user, then the handler is called for that user on this thread
    /// before this returns. A handler that starts a watch from the UI thread therefore
    /// receives its results on the UI thread. This never waits for a different handler.
    /// </remarks>
    /// <param name="withUser">Called with the user, and returns the action that cleans up</param>
    /// <returns>The handler to pass to <see cref="RemoveHandler"/></returns>
    public Handler AddHandler(Func<User, Action> withUser)
    {
        var handler = new Handler(withUser);
        lock (syncRoot)
        {
            // Claim the handler while adding it, so that no other thread runs it first.
            handler.Running = true;
            handlers = handlers.Add(handler);
        }
        RunClaimed(handler, clearOnly: false)?.Throw();
        return handler;
    }

    /// <summary>
    /// Remove a handler that was previously registered with <see cref="AddHandler(Func{User, Action})"/>.
    /// Its operations are cleaned up before this returns.
    /// </summary>
    /// <remarks>
    /// If this handler is running on another thread, this waits for it, and that thread
    /// cleans up. So a handler that waits for the thread that removes it, such as by
    /// dispatching to the UI thread and blocking, will deadlock. This never waits for a
    /// different handler. When it is called from within a handler, of this provider or of
    /// another, it does not wait at all, because two handlers could then wait for each other; the cleanup follows as soon as
    /// the running handler returns.
    /// </remarks>
    /// <param name="handler">The handler that was returned from AddHandler.</param>
    public void RemoveHandler(Handler handler)
    {
        lock (syncRoot)
        {
            handlers = handlers.Remove(handler);
            handler.Registered = false;
        }
        BringUpToDate(handler, clearOnly: false)?.Throw();
    }

    private void ChangeUser(User? user)
    {
        ImmutableList<Handler> handlers;
        lock (syncRoot)
        {
            this.user = user;
            userVersion++;
            handlers = this.handlers;
        }
        // Clean up after the previous user before starting for the next. A handler that
        // another thread has claimed, or adds from here on, does not wait for this pass.
        foreach (var handler in handlers)
        {
            LogError(BringUpToDate(handler, clearOnly: true));
        }
        foreach (var handler in handlers)
        {
            LogError(BringUpToDate(handler, clearOnly: false));
        }
    }

    /// <summary>
    /// Brings a handler up to date with the current user, or waits for the thread that is
    /// already doing so.
    /// </summary>
    /// <remarks>
    /// Only a thread that is not inside a handler waits. Such a thread has claimed nothing
    /// that another could be waiting for, so the waits cannot form a cycle. A thread that is
    /// inside a handler returns at once, and leaves the work to the thread that claimed it,
    /// which looks for more before it lets go.
    /// </remarks>
    /// <returns>The first exception that the handler threw</returns>
    private ExceptionDispatchInfo? BringUpToDate(Handler handler, bool clearOnly)
    {
        lock (syncRoot)
        {
            while (handler.Running)
            {
                if (runningOnThisThread > 0)
                {
                    return null;
                }
                Monitor.Wait(syncRoot);
            }
            handler.Running = true;
        }
        return RunClaimed(handler, clearOnly);
    }

    /// <summary>
    /// Cleans up and calls a handler that this thread has claimed, until it is up to date,
    /// and then releases it.
    /// </summary>
    private ExceptionDispatchInfo? RunClaimed(Handler handler, bool clearOnly)
    {
        ExceptionDispatchInfo? thrown = null;
        while (true)
        {
            Action? clear;
            User? next;
            lock (syncRoot)
            {
                bool current = handler.Registered && handler.AppliedVersion == userVersion;
                clear = current ? null : handler.Clear;
                next = current || !handler.Registered ? null : user;
                if (clear != null)
                {
                    handler.Clear = null;
                }
                else if (next != null && !clearOnly)
                {
                    handler.AppliedVersion = userVersion;
                }
                else
                {
                    handler.Running = false;
                    Monitor.PulseAll(syncRoot);
                    return thrown;
                }
            }

            runningOnThisThread++;
            try
            {
                if (clear != null)
                {
                    clear();
                }
                else
                {
                    var clearAction = handler.WithUser(next!);
                    lock (syncRoot)
                    {
                        handler.Clear = clearAction;
                    }
                }
            }
            catch (Exception ex)
            {
                if (thrown == null)
                {
                    thrown = ExceptionDispatchInfo.Capture(ex);
                }
                else
                {
                    logger.LogError(ex, "Error in user handler");
                }
            }
            finally
            {
                runningOnThisThread--;
            }
        }
    }

    private void LogError(ExceptionDispatchInfo? thrown)
    {
        if (thrown != null)
        {
            // Continue with the rest of the handlers
            logger.LogError(thrown.SourceException, "Error in user handler");
        }
    }
}
