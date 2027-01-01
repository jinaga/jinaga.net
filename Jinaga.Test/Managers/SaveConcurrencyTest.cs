#nullable enable

using Jinaga.Facts;
using Jinaga.Managers;
using Jinaga.Projections;
using Jinaga.Services;
using Jinaga.Storage;
using Jinaga.Test.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;

namespace Jinaga.Test.Managers;

/// <summary>
/// Reading the outbound queue, posting a batch and acknowledging it is one step that only
/// one caller is in at a time. Two paths reach it independently — <c>Fact</c> calls it
/// directly when the store is not persistent, and <c>Push</c> calls it from the queue
/// processor — so before the step was exclusive, a caller that read the queue while
/// another caller's post was in flight posted the same facts a second time. The replicator
/// retried and nothing was lost, but the request was redundant and its transaction failed
/// on a duplicate key.
/// </summary>
public class SaveConcurrencyTest
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long a test waits for a post that must not happen. A second post appears within
    /// milliseconds when nothing keeps it out, so a window this wide separates "it cannot
    /// happen" from "it has not happened yet".
    /// </summary>
    private static readonly TimeSpan OverlapWindow = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Long enough that the debounce never elapses during a test, so the only thing that
    /// sends the queue is an explicit Push or a Fact on a store that is not persistent.
    /// </summary>
    private const int DelayLongerThanAnyTest = 60000;

    private static JinagaClient CreateClient(GatedFakeNetwork network) =>
        new JinagaClient(
            new MemoryStore(),
            network,
            ImmutableList<Specification>.Empty,
            NullLoggerFactory.Instance,
            new JinagaClientOptions
            {
                QueueProcessingDelay = DelayLongerThanAnyTest
            });

    private static NetworkManager CreateNetworkManager(GatedFakeNetwork network, MemoryStore store) =>
        new NetworkManager(
            network,
            store,
            NullLoggerFactory.Instance,
            (graph, cancellationToken) => Task.CompletedTask,
            maxBatchSize: 100);

    private static FactGraph GraphOf(string identifier)
    {
        var fact = Fact.Create(
            "Test.Fact",
            ImmutableList.Create(new Field("identifier", new FieldValueString(identifier))),
            ImmutableList<Predecessor>.Empty);
        return FactGraph.Empty.Add(new FactEnvelope(fact, ImmutableList<FactSignature>.Empty));
    }

    /// <summary>
    /// Criterion 1. An application meets this by uploading content from a subscription
    /// handler: the handler's Push reaches the queue while the post inside Fact is still in
    /// flight, because Fact notifies the handlers before it posts.
    /// </summary>
    [Fact]
    public async Task Fact_WhenAPushOverlapsThePost_PostsTheFactOnce()
    {
        var network = new GatedFakeNetwork();
        var j = CreateClient(network);

        network.HoldPosts();
        var saving = Task.Run(() => j.Fact(new TestFact("overlapped")));
        (await network.WaitForPosts(1, Timeout))
            .Should().BeTrue("Fact posts the fact it saved");

        var pushing = Task.Run(() => j.Push());
        bool overlappingPost = await network.WaitForPosts(2, OverlapWindow);

        network.ReleasePosts();
        await saving.WaitAsync(Timeout);
        await pushing.WaitAsync(Timeout);

        overlappingPost.Should().BeFalse(
            "a Push cannot read the queue while the post that Fact started is in flight");
        network.PostsCarrying("overlapped").Should().Be(1);
    }

    /// <summary>
    /// Criterion 2. Concurrent Fact calls reach the same step with no content involved.
    /// </summary>
    [Fact]
    public async Task Fact_WhenCallsOverlap_PostsEachFactOnceAndCompletesAfterItWasPosted()
    {
        var network = new GatedFakeNetwork();
        var j = CreateClient(network);
        var identifiers = Enumerable.Range(0, 5)
            .Select(index => $"fact{index}")
            .ToImmutableList();

        network.HoldPosts();
        var saving = identifiers
            .Select(identifier => Task.Run(async () =>
            {
                await j.Fact(new TestFact(identifier));
                // The posts as they stood the moment this call returned.
                return network.Posts;
            }))
            .ToImmutableList();
        (await network.WaitForPosts(1, Timeout))
            .Should().BeTrue("the first of the concurrent calls posts what it read");
        bool overlappingPost = await network.WaitForConcurrentPosts(2, OverlapWindow);

        network.ReleasePosts();
        var postsWhenEachReturned = await Task.WhenAll(
            saving.Select(call => call.WaitAsync(Timeout)));

        overlappingPost.Should().BeFalse(
            "only one caller at a time reads the queue and posts it");
        foreach (var identifier in identifiers)
        {
            network.PostsCarrying(identifier).Should().Be(1,
                "{0} should be posted once", identifier);
        }
        for (int index = 0; index < identifiers.Count; index++)
        {
            postsWhenEachReturned[index].SelectMany(post => post)
                .Should().Contain(identifiers[index],
                    "each call completes only after its own fact was posted");
        }
    }

    /// <summary>
    /// Criterion 3. This covers the wait the exclusive step introduces, so it does not fail
    /// before the change: without the step there is nothing to wait for.
    /// </summary>
    [Fact]
    public async Task Save_WhenThePostFails_TheCallerWhosePassItWasThrowsAndTheWaiterRetries()
    {
        var network = new GatedFakeNetwork();
        network.FailPost(1);
        var store = new MemoryStore();
        var networkManager = CreateNetworkManager(network, store);
        await store.Save(GraphOf("first"), true, CancellationToken.None);

        network.HoldPosts();
        var failing = Task.Run(() => networkManager.Save(CancellationToken.None));
        (await network.WaitForPosts(1, Timeout))
            .Should().BeTrue("the first caller's pass posts what it read");

        // The second caller's fact is queued while the first caller's post is in flight.
        await store.Save(GraphOf("second"), true, CancellationToken.None);
        var waiting = Task.Run(() => networkManager.Save(CancellationToken.None));

        network.ReleasePosts();

        var thrown = await Record.ExceptionAsync(() => failing);
        thrown.Should().BeOfType<InvalidOperationException>(
            "the caller whose pass it was receives the exception");
        await waiting.WaitAsync(Timeout);

        network.Posts.Should().HaveCount(2);
        network.Posts[1].Should().BeEquivalentTo(new[] { "first", "second" },
            "the caller that waited reads the queue again, which still holds what the failed pass never acknowledged");
    }

    /// <summary>
    /// Criterion 4. Also covers the wait the exclusive step introduces. Before the change
    /// there is nothing to wait for, so the second caller is inside its own post instead and
    /// the cancellation never reaches it.
    /// </summary>
    [Fact]
    public async Task Save_WhenTheWaitingCallerIsCancelled_EndsThatWaitAndLeavesThePostAlone()
    {
        var network = new GatedFakeNetwork();
        var store = new MemoryStore();
        var networkManager = CreateNetworkManager(network, store);
        var reportedBothQueued = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        networkManager.OnStatusChanged += status =>
        {
            if (status.IsSaving && status.QueueLength == 2)
            {
                reportedBothQueued.TrySetResult(true);
            }
        };
        await store.Save(GraphOf("posting"), true, CancellationToken.None);

        network.HoldPosts();
        var posting = Task.Run(() => networkManager.Save(CancellationToken.None));
        (await network.WaitForPosts(1, Timeout))
            .Should().BeTrue("the first caller's pass posts what it read");

        await store.Save(GraphOf("cancelled"), true, CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        var waiting = Task.Run(() => networkManager.Save(cancellation.Token));
        (await Task.WhenAny(reportedBothQueued.Task, Task.Delay(Timeout)))
            .Should().Be(reportedBothQueued.Task,
                "the caller reports the queue it intends to send before it waits for the step");

        cancellation.Cancel();

        // Bounded, so a caller that the cancellation did not reach fails this test rather
        // than hanging it.
        var thrown = await Record.ExceptionAsync(() => waiting.WaitAsync(Timeout));
        thrown.Should().BeAssignableTo<OperationCanceledException>(
            "cancelling a caller that is waiting ends that caller's wait");
        posting.IsCompleted.Should().BeFalse(
            "the post in progress is not affected");

        network.ReleasePosts();
        await posting.WaitAsync(Timeout);

        network.Posts.Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new[] { "posting" },
                "the cancelled caller posted nothing, and the pass in progress sent what it had read");
    }
}
