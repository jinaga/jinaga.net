using Jinaga.UnitTest;
using Jinaga.Test.Model;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;

namespace Jinaga.Test.Managers;

/// <summary>
/// A status handler is application code. A caller on another thread must not wait for it,
/// and the handlers must still receive the statuses one at a time and in order.
/// </summary>
public class StatusConcurrencyTest
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Fact_WhileAStatusHandlerRunsOnAnotherThread_DoesNotWait()
    {
        var j = JinagaTest.Create();
        var delivered = new ConcurrentQueue<JinagaStatus>();
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        int running = 0;
        bool overlapped = false;
        j.OnStatusChanged += status =>
        {
            overlapped |= Interlocked.Increment(ref running) > 1;
            delivered.Enqueue(status);
            if (delivered.Count == 1)
            {
                started.Set();
                release.Wait(Timeout * 3);
            }
            Interlocked.Decrement(ref running);
        };

        var held = Task.Factory.StartNew(
            () => j.Fact(new Airline("held")), TaskCreationOptions.LongRunning).Unwrap();
        bool finished;
        int deliveredWhileHeld;
        try
        {
            started.Wait(Timeout).Should().BeTrue("the save should report a status");
            var saving = Task.Factory.StartNew(
                () => j.Fact(new Airline("other")), TaskCreationOptions.LongRunning).Unwrap();
            finished = await Task.WhenAny(saving, Task.Delay(Timeout)) == saving;
            deliveredWhileHeld = delivered.Count;
        }
        finally
        {
            release.Set();
        }
        await held.WaitAsync(Timeout);

        finished.Should().BeTrue("a save should not wait for the handler of another");
        deliveredWhileHeld.Should().Be(1, "the statuses wait for the handler that is running");
        overlapped.Should().BeFalse();
        delivered.Count.Should().BeGreaterThan(2);
        delivered.Last().IsSaving.Should().BeFalse("the last status is delivered last");
    }

    [Fact]
    public async Task OnStatusChanged_AfterAHandlerThrows_DeliversLaterStatuses()
    {
        var j = JinagaTest.Create();
        int calls = 0;
        j.OnStatusChanged += _ =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                throw new InvalidOperationException("handler");
            }
        };

        try
        {
            await j.Fact(new Airline("first"));
        }
        catch (InvalidOperationException)
        {
        }
        int callsAfterThrowing = calls;
        await j.Fact(new Airline("second"));

        calls.Should().BeGreaterThan(callsAfterThrowing);
    }
}
