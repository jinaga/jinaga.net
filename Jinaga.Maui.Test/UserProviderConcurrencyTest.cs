using System.Collections.Concurrent;
using Jinaga.Maui.Authentication;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jinaga.Maui.Test;

/// <summary>
/// Handlers are application code. They run on the thread that needs them to run, and a
/// caller must not wait for a handler other than its own, or two callers can deadlock.
/// </summary>
public class UserProviderConcurrencyTest
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private static readonly User Alice = new User("alice");
    private static readonly User Bob = new User("bob");

    private readonly UserProvider userProvider = new UserProvider(NullLogger<UserProvider>.Instance);
    private readonly ConcurrentQueue<string> log = new();

    [Fact]
    public void AddHandler_WhenLoggedIn_RunsOnTheCallingThreadBeforeReturning()
    {
        userProvider.SetUser(Alice);
        int? thread = null;

        userProvider.AddHandler(_ => { thread = Environment.CurrentManagedThreadId; return () => { }; });

        thread.Should().Be(Environment.CurrentManagedThreadId);
    }

    [Fact]
    public async Task AddHandler_WhileAnotherHandlerRuns_DoesNotWait()
    {
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        userProvider.AddHandler(_ => { started.Set(); release.Wait(Timeout * 2); return () => { }; });
        var setting = Run(() => userProvider.SetUser(Alice));
        started.Wait(Timeout).Should().BeTrue();

        User? added = null;
        int? thread = null;
        int? caller = null;
        var adding = Run(() =>
        {
            caller = Environment.CurrentManagedThreadId;
            userProvider.AddHandler(user =>
            {
                added = user;
                thread = Environment.CurrentManagedThreadId;
                return () => { };
            });
        });
        bool finished = await Finishes(adding);
        release.Set();
        await Task.WhenAll(setting, adding).WaitAsync(Timeout * 2);

        finished.Should().BeTrue("adding a handler should not wait for a different one");
        added.Should().Be(Alice);
        thread.Should().Be(caller);
    }

    [Fact]
    public async Task RemoveHandler_WhileAnAddedHandlerWaitsForTheRemovingThread_DoesNotDeadlock()
    {
        // The added handler dispatches to the UI thread and waits, while the UI thread is
        // removing the handler of the view it is leaving.
        userProvider.SetUser(Alice);
        var leaving = userProvider.AddHandler(Logged("leaving"));
        using var started = new ManualResetEventSlim();
        using var removed = new ManualResetEventSlim();
        bool deadlocked = false;

        var adding = Run(() => userProvider.AddHandler(_ =>
        {
            started.Set();
            deadlocked = !removed.Wait(Timeout);
            return () => { };
        }));
        started.Wait(Timeout).Should().BeTrue();
        var removing = Run(() => { userProvider.RemoveHandler(leaving); removed.Set(); });
        await Task.WhenAll(adding, removing).WaitAsync(Timeout * 3);

        deadlocked.Should().BeFalse();
        log.Should().Equal("leaving alice", "leaving clear");
    }

    [Fact]
    public async Task RemoveHandler_WhenTwoCleanupsRemoveEachOther_DoesNotDeadlock()
    {
        userProvider.SetUser(Alice);
        using var bothCleaning = new Barrier(2);
        int cleanups = 0;
        UserProvider.Handler? first = null;
        UserProvider.Handler? second = null;
        UserProvider.Handler AddRemoverOf(Func<UserProvider.Handler> other) =>
            userProvider.AddHandler(_ => () =>
            {
                Interlocked.Increment(ref cleanups);
                bothCleaning.SignalAndWait(TimeSpan.FromSeconds(1));
                userProvider.RemoveHandler(other());
            });
        first = AddRemoverOf(() => second!);
        second = AddRemoverOf(() => first!);

        var removing = Task.WhenAll(
            Run(() => userProvider.RemoveHandler(first)),
            Run(() => userProvider.RemoveHandler(second)));

        (await Finishes(removing)).Should().BeTrue("neither cleanup should wait for the other");
        cleanups.Should().Be(2);
    }

    [Fact]
    public async Task ClearUser_FromTwoHandlersAtOnce_DoesNotDeadlock()
    {
        // Two views each log the user out when they fail to load.
        userProvider.SetUser(Alice);
        using var bothRunning = new Barrier(2);
        int cleanups = 0;
        Func<User, Action> loggingOut = _ =>
        {
            bothRunning.SignalAndWait(TimeSpan.FromSeconds(1));
            userProvider.ClearUser();
            return () => Interlocked.Increment(ref cleanups);
        };

        var adding = Task.WhenAll(
            Run(() => userProvider.AddHandler(loggingOut)),
            Run(() => userProvider.AddHandler(loggingOut)));

        (await Finishes(adding)).Should().BeTrue("neither handler should wait for the other");
        cleanups.Should().Be(2, "each handler is cleaned up once it returns");
    }

    [Fact]
    public async Task RemoveHandler_WhileThatHandlerRuns_ReturnsAfterItsCleanup()
    {
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var handler = userProvider.AddHandler(_ =>
        {
            started.Set();
            release.Wait(Timeout);
            return () => log.Enqueue("clear");
        });
        var setting = Run(() => userProvider.SetUser(Alice));
        started.Wait(Timeout).Should().BeTrue();

        var removing = Run(() => { userProvider.RemoveHandler(handler); log.Enqueue("removed"); });
        await Task.Delay(100);
        log.Should().BeEmpty();
        release.Set();
        await Task.WhenAll(setting, removing).WaitAsync(Timeout);

        log.Should().Equal("clear", "removed");
    }

    [Fact]
    public async Task SetUser_WhileAHandlerIsBeingAdded_BringsItUpToDate()
    {
        userProvider.SetUser(Alice);
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var adding = Run(() => userProvider.AddHandler(user =>
        {
            log.Enqueue(user.publicKey);
            started.Set();
            release.Wait(Timeout);
            return () => log.Enqueue("clear " + user.publicKey);
        }));
        started.Wait(Timeout).Should().BeTrue();

        var setting = Run(() => userProvider.SetUser(Bob));
        await Task.Delay(100);
        release.Set();
        await Task.WhenAll(adding, setting).WaitAsync(Timeout);

        log.Should().Equal("alice", "clear alice", "bob");
    }

    [Fact]
    public void SetUser_ClearsEveryHandlerBeforeRunningAny()
    {
        userProvider.AddHandler(Logged("a"));
        userProvider.AddHandler(Logged("b"));

        userProvider.SetUser(Alice);
        userProvider.SetUser(Bob);
        userProvider.ClearUser();
        userProvider.ClearUser();

        log.Should().Equal("a alice", "b alice", "a clear", "b clear", "a bob", "b bob", "a clear", "b clear");
    }

    [Fact]
    public void RemoveHandler_FromItsOwnHandler_CleansUpWhenTheHandlerReturns()
    {
        UserProvider.Handler? handler = null;
        handler = userProvider.AddHandler(_ =>
        {
            userProvider.RemoveHandler(handler!);
            return () => log.Enqueue("clear");
        });

        userProvider.SetUser(Alice);
        userProvider.SetUser(Bob);

        log.Should().Equal("clear");
    }

    [Fact]
    public void AHandlerThatThrows_ReachesTheCallerOfAddHandlerButNotOfSetUser()
    {
        userProvider.AddHandler(_ => throw new InvalidOperationException("set"));
        userProvider.AddHandler(Logged("next"));

        userProvider.SetUser(Alice);
        var adding = () => userProvider.AddHandler(_ => throw new InvalidOperationException("add"));

        log.Should().Equal("next alice");
        adding.Should().Throw<InvalidOperationException>().WithMessage("add");
    }

    [Fact]
    public async Task ManyThreads_AlwaysFinishAndCleanUpEveryHandlerOnce()
    {
        int applied = 0;
        int cleaned = 0;
        int overlaps = 0;
        var shared = new ConcurrentBag<UserProvider.Handler>();

        UserProvider.Handler Add(Random random)
        {
            int active = 0;
            int action = random.Next(6);
            return userProvider.AddHandler(_ =>
            {
                if (Interlocked.Increment(ref active) != 1) Interlocked.Increment(ref overlaps);
                Interlocked.Increment(ref applied);
                // Some handlers call back into the provider, as application code can.
                if (action == 0 && shared.TryTake(out var other)) userProvider.RemoveHandler(other);
                return () =>
                {
                    if (Interlocked.Decrement(ref active) != 0) Interlocked.Increment(ref overlaps);
                    Interlocked.Increment(ref cleaned);
                    if (action == 1 && shared.TryTake(out var another)) userProvider.RemoveHandler(another);
                };
            });
        }

        var working = Task.WhenAll(Enumerable.Range(0, 6).Select(seed => Run(() =>
        {
            var random = new Random(seed);
            for (int i = 0; i < 1500; i++)
            {
                switch (random.Next(8))
                {
                    case 0: userProvider.SetUser(random.Next(2) == 0 ? Alice : Bob); break;
                    case 1: userProvider.ClearUser(); break;
                    case 2: case 3: case 4: shared.Add(Add(random)); break;
                    default: if (shared.TryTake(out var handler)) userProvider.RemoveHandler(handler); break;
                }
            }
        })));

        (await Finishes(working, 6)).Should().BeTrue("no thread should be deadlocked");
        userProvider.ClearUser();
        overlaps.Should().Be(0);
        applied.Should().BeGreaterThan(0);
        cleaned.Should().Be(applied);
    }

    private Func<User, Action> Logged(string name) => user =>
    {
        log.Enqueue($"{name} {user.publicKey}");
        return () => log.Enqueue($"{name} clear");
    };

    private static Task Run(Action action) =>
        Task.Factory.StartNew(action, TaskCreationOptions.LongRunning);

    private static async Task<bool> Finishes(Task task, int timeouts = 1)
    {
        bool finished = await Task.WhenAny(task, Task.Delay(Timeout * timeouts)) == task;
        if (finished) await task;
        return finished;
    }
}
