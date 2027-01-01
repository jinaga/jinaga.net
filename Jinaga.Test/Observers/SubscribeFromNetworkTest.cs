using Jinaga.Facts;
using Jinaga.Serialization;
using Jinaga.Services;
using Jinaga.Storage;
using Jinaga.Test.Fakes;
using Jinaga.Test.Model;
using Microsoft.Extensions.Logging.Abstractions;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Threading;
using Xunit.Abstractions;

namespace Jinaga.Test.Observers;
public class SubscribeFromNetworkTest
{
    /// <summary>
    /// Every wait on <see cref="IObserver.Loaded"/> is bounded, so a load that never
    /// completes fails the test rather than hanging the run.
    /// </summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    /// <summary>
    /// A queue processing delay no test outlasts, so a queued fact stays queued until
    /// something asks for it to be sent.
    /// </summary>
    private const int DelayLongerThanAnyTest = 60000;

    /// <summary>
    /// The offices of a company, which the fake declares as whatever feeds the test chose.
    /// </summary>
    private static readonly Specification<Company, Office> OfficesInCompany = Given<Company>.Match((company, facts) =>
        from office in facts.OfType<Office>()
        where office.company == company
        select office
    );

    private ITestOutputHelper output;

    public SubscribeFromNetworkTest(ITestOutputHelper output)
    {
        this.output = output;
    }

    [Fact]
    public async Task Subscribe_EmptyUpstream()
    {
        var j = GivenJinagaClient(new FakeNetwork(output));

        var viewModel = new CompanyViewModel();
        var watch = viewModel.Load(j, "contoso");

        try
        {
            await watch.Loaded;
            viewModel.Offices.Should().BeEmpty();
        }
        finally
        {
            watch.Stop();
        }
    }

    [Fact]
    public async Task Subscribe_SingleUnnamedOffice()
    {
        var network = new FakeNetwork(output);
        var contoso = new Company("contoso");
        var dallas = new City("Dallas");
        var dallasOffice = new Office(contoso, dallas);
        network.AddFeed("offices", new object[]
        {
            dallasOffice
        });

        var j = GivenJinagaClient(network);

        var viewModel = new CompanyViewModel();
        var watch = viewModel.Load(j, "contoso");

        try
        {
            await watch.Loaded;
            viewModel.Offices.Should().ContainSingle().Which
                .Name.Should().BeNull();
        }
        finally
        {
            watch.Stop();
        }
    }

    [Fact]
    public async Task Subscribe_SingleNamedOffice()
    {
        var network = new FakeNetwork(output);
        var contoso = new Company("contoso");
        var dallas = new City("Dallas");
        var dallasOffice = new Office(contoso, dallas);
        var dallasOfficeName = new OfficeName(dallasOffice, "Dallas", new OfficeName[0]);
        network.AddFeed("offices", new object[]
        {
            dallasOffice
        }, 1);
        network.AddFeed("officeNames", new object[]
        {
            dallasOfficeName
        }, 1);

        var j = GivenJinagaClient(network);

        var viewModel = new CompanyViewModel();
        var watch = viewModel.Load(j, "contoso");

        try
        {
            await watch.Loaded;
            viewModel.Offices.Should().ContainSingle().Which
                .Name.Should().Be("Dallas");
        }
        finally
        {
            watch.Stop();
        }
    }

    [Fact]
    public async Task Subscribe_SingleOfficeThreeNames()
    {
        var network = new FakeNetwork(output);
        var contoso = new Company("contoso");
        var dallas = new City("Dallas");
        var dallasOffice = new Office(contoso, dallas);
        var dallasOfficeName1 = new OfficeName(dallasOffice, "Dallas One", new OfficeName[0]);
        var dallasOfficeName2 = new OfficeName(dallasOffice, "Dallas Two", new OfficeName[] { dallasOfficeName1 });
        var dallasOfficeName3 = new OfficeName(dallasOffice, "Dallas Three", new OfficeName[] { dallasOfficeName2 });
        network.AddFeed("offices", new object[]
        {
            dallasOffice
        }, 1);
        network.AddFeed("officeNames", new object[]
        {
            dallasOfficeName1,
            dallasOfficeName2,
            dallasOfficeName3
        }, 1);

        var j = GivenJinagaClient(network);

        var viewModel = new CompanyViewModel();
        var watch = viewModel.Load(j, "contoso");

        try
        {
            await watch.Loaded;
            viewModel.Offices.Should().ContainSingle().Which
                .Name.Should().Be("Dallas Three");
        }
        finally
        {
            watch.Stop();
        }
    }

    [Fact]
    public async Task Subscribe_FeedTheReplicatorPermitsOnlyWhileAConditionHolds_Loads()
    {
        var network = new DecidedFeedNetwork()
            .Declare("offices", DistributionDecision.Reactive, DistributionDenialCode.PrincipalExcluded);

        var j = GivenJinagaClient(network);
        var observer = j.Subscribe(OfficesInCompany, new Company("contoso"), office => { });

        try
        {
            // The replicator holds the stream open and sends nothing, because a later fact
            // can grant access. There is no first response to wait for.
            await network.StreamsOpenedOn("offices", 1).WaitAsync(Patience);
            await observer.Loaded.WaitAsync(Patience);
        }
        finally
        {
            observer.Stop();
        }
    }

    [Fact]
    public async Task Subscribe_FactDeliveredOnAPendingFeedAfterTheLoad_ReachesTheAddedHandler()
    {
        var contoso = new Company("contoso");
        var dallas = new City("Dallas");
        var dallasOffice = new Office(contoso, dallas);

        var network = new DecidedFeedNetwork()
            .Declare("offices", DistributionDecision.Reactive, DistributionDenialCode.PrincipalExcluded);
        network.ResponseGraph = GraphOf(contoso, dallas, dallasOffice);

        var j = GivenJinagaClient(network);
        var added = new TaskCompletionSource<Office>(TaskCreationOptions.RunContinuationsAsynchronously);
        var observer = j.Subscribe(OfficesInCompany, contoso, office => added.TrySetResult(office));

        try
        {
            await network.StreamsOpenedOn("offices", 1).WaitAsync(Patience);
            await observer.Loaded.WaitAsync(Patience);
            int declarations = network.FeedsCallCount;

            // The same stream, still open, delivers the fact a later grant made readable.
            await network.Deliver("offices", ImmutableList.Create(ReferenceOf(dallasOffice)), "bookmark-1");

            (await added.Task.WaitAsync(Patience)).Should().Be(dallasOffice);
            // No second declaration: the stream the load passed over is the one that delivered.
            network.FeedsCallCount.Should().Be(declarations);
        }
        finally
        {
            observer.Stop();
        }
    }

    [Fact]
    public async Task Subscribe_AuthorizedFeedBesideAPendingOne_LoadsOnTheAuthorizedFeedsFirstResponse()
    {
        var network = new DecidedFeedNetwork()
            .Declare("offices", DistributionDecision.Authorized)
            .Declare("photos", DistributionDecision.Reactive, DistributionDenialCode.PrincipalExcluded);

        var j = GivenJinagaClient(network);
        var observer = j.Subscribe(OfficesInCompany, new Company("contoso"), office => { });

        try
        {
            await network.StreamsOpenedOn("offices", 1).WaitAsync(Patience);
            await network.StreamsOpenedOn("photos", 1).WaitAsync(Patience);

            // The authorized feed has not answered, so the load is still waiting on it.
            observer.Loaded.IsCompleted.Should().BeFalse();

            await network.Deliver("offices", ImmutableList<FactReference>.Empty, "bookmark-1");

            await observer.Loaded.WaitAsync(Patience);
        }
        finally
        {
            observer.Stop();
        }
    }

    [Fact]
    public async Task Subscribe_ErrorOnAPendingFeedBeforeItsFirstResponse_LeavesTheLoadAndOpensTheStreamAgain()
    {
        var network = new DecidedFeedNetwork()
            .Declare("offices", DistributionDecision.Authorized)
            .Declare("photos", DistributionDecision.Reactive, DistributionDenialCode.PrincipalExcluded);

        var j = GivenJinagaClient(network);
        var observer = j.Subscribe(OfficesInCompany, new Company("contoso"), office => { });

        try
        {
            await network.StreamsOpenedOn("photos", 1).WaitAsync(Patience);

            // Neither feed has answered, so the load is still waiting.
            observer.Loaded.IsCompleted.Should().BeFalse();
            network.Fail("photos", new InvalidOperationException("Simulated dropped connection"));

            // A stream nobody waits for has nobody to fault, so the error takes the path a
            // later error takes: the stream is opened again.
            await network.StreamsOpenedOn("photos", 2).WaitAsync(Patience);

            await network.Deliver("offices", ImmutableList<FactReference>.Empty, "bookmark-1");
            await observer.Loaded.WaitAsync(Patience);
        }
        finally
        {
            observer.Stop();
        }
    }

    [Fact]
    public async Task Subscribe_ErrorOnAnAuthorizedFeedBeforeItsFirstResponse_FaultsTheLoad()
    {
        var network = new DecidedFeedNetwork()
            .Declare("offices", DistributionDecision.Authorized);
        network.FailEveryStreamOn("offices", new InvalidOperationException("Simulated refusal"));

        var j = GivenJinagaClient(network);
        var observer = j.Subscribe(OfficesInCompany, new Company("contoso"), office => { });

        try
        {
            Func<Task> load = () => observer.Loaded.WaitAsync(Patience);
            await load.Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("Simulated refusal");
        }
        finally
        {
            observer.Stop();
        }
    }

    [Fact]
    public async Task Stop_ClosesThePendingFeedsStream()
    {
        var network = new DecidedFeedNetwork()
            .Declare("offices", DistributionDecision.Reactive, DistributionDenialCode.PrincipalExcluded);

        var j = GivenJinagaClient(network);
        var observer = j.Subscribe(OfficesInCompany, new Company("contoso"), office => { });

        await observer.Loaded.WaitAsync(Patience);

        // The feed is subscribed by the time the load completes, rather than on a tick that
        // has not run yet, so the stop that follows has a stream to close.
        var stream = network.StreamsOn("offices").Should().ContainSingle().Subject;
        stream.CancellationToken.IsCancellationRequested.Should().BeFalse();

        observer.Stop();

        stream.CancellationToken.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task Stop_DirectlyAfterSubscribe_CallsNoHandlerForAFactSavedLater()
    {
        var network = new DecidedFeedNetwork()
            .Declare("offices", DistributionDecision.Reactive, DistributionDenialCode.PrincipalExcluded);

        var j = GivenJinagaClient(network);
        var contoso = new Company("contoso");
        int added = 0;
        var observer = j.Subscribe(OfficesInCompany, contoso, office => { Interlocked.Increment(ref added); });

        observer.Stop();

        // The background work has ended, so whatever it registered is registered by now.
        await observer.Cached.WaitAsync(Patience);
        await observer.Loaded.WaitAsync(Patience);
        await j.Fact(new Office(contoso, new City("Dallas")));

        added.Should().Be(0);
        network.StreamsOn("offices").Should().NotContain(stream => !stream.CancellationToken.IsCancellationRequested);
    }

    [Fact]
    public async Task Stop_WhileTheFeedsAreBeingDeclared_LeavesNoStreamOpen()
    {
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var network = new DecidedFeedNetwork()
            .Declare("offices", DistributionDecision.Reactive, DistributionDenialCode.PrincipalExcluded)
            .HoldDeclarationsUntil(release.Task);

        var j = GivenJinagaClient(network);
        var observer = j.Subscribe(OfficesInCompany, new Company("contoso"), office => { });
        await network.Declared.WaitAsync(Patience);

        observer.Stop();
        release.SetResult(true);

        await observer.Cached.WaitAsync(Patience);
        await observer.Loaded.WaitAsync(Patience);
        network.StreamsOn("offices").Should().NotContain(stream => !stream.CancellationToken.IsCancellationRequested);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stop_WhileADeclarationIsNeverAnswered_CompletesTheLoad(bool keepAlive)
    {
        var network = new DecidedFeedNetwork()
            .Declare("offices", DistributionDecision.Authorized)
            .HoldDeclarationsUntil(new TaskCompletionSource<bool>().Task);

        var j = GivenJinagaClient(network);
        var observer = keepAlive
            ? j.Subscribe(OfficesInCompany, new Company("contoso"), office => { })
            : j.Watch(OfficesInCompany, new Company("contoso"), office => { });
        await network.Declared.WaitAsync(Patience);

        observer.Stop();

        await observer.Cached.WaitAsync(Patience);
        await observer.Loaded.WaitAsync(Patience);
    }

    [Fact]
    public async Task Stop_WhileWaitingForTheFirstResponse_ClosesTheStreamAndCompletesTheLoad()
    {
        var network = new DecidedFeedNetwork()
            .Declare("offices", DistributionDecision.Authorized);

        var j = GivenJinagaClient(network);
        var observer = j.Subscribe(OfficesInCompany, new Company("contoso"), office => { });
        await network.StreamsOpenedOn("offices", 1).WaitAsync(Patience);

        observer.Stop();

        await observer.Cached.WaitAsync(Patience);
        await observer.Loaded.WaitAsync(Patience);
        network.StreamsOn("offices").Should().ContainSingle()
            .Which.CancellationToken.IsCancellationRequested.Should().BeTrue();

        // The load did not complete, so the next observer is not told that it did.
        var next = j.Subscribe(OfficesInCompany, new Company("contoso"), office => { });
        (await next.Cached.WaitAsync(Patience)).Should().BeFalse();
        next.Stop();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stop_OneOfTwoObserversWaitingOnASharedFeed_LeavesTheOtherWaiting(bool stopTheOneThatOpenedTheStream)
    {
        var network = new DecidedFeedNetwork()
            .Declare("offices", DistributionDecision.Authorized);

        var j = GivenJinagaClient(network);
        var opener = j.Subscribe(OfficesInCompany, new Company("contoso"), office => { });
        await network.StreamsOpenedOn("offices", 1).WaitAsync(Patience);
        var joiner = j.Subscribe(OfficesInCompany, new Company("contoso"), office => { });
        // Give the second caller time to start waiting on the stream the first one opened.
        await Task.WhenAny(joiner.Loaded, Task.Delay(TimeSpan.FromMilliseconds(500)));

        var (stopped, remaining) = stopTheOneThatOpenedTheStream ? (opener, joiner) : (joiner, opener);
        stopped.Stop();
        await stopped.Loaded.WaitAsync(Patience);

        var stream = network.StreamsOn("offices").Should().ContainSingle().Subject;
        stream.CancellationToken.IsCancellationRequested.Should().BeFalse();
        remaining.Loaded.IsCompleted.Should().BeFalse();

        await network.Deliver("offices", ImmutableList<FactReference>.Empty, "bookmark-1");
        await remaining.Loaded.WaitAsync(Patience);
        stream.CancellationToken.IsCancellationRequested.Should().BeFalse();

        remaining.Stop();
        stream.CancellationToken.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task Stop_OneOfTwoObserversSharingADeclaration_LeavesTheDeclarationForTheOther()
    {
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var network = new DecidedFeedNetwork()
            .Declare("offices", DistributionDecision.Reactive, DistributionDenialCode.PrincipalExcluded)
            .HoldDeclarationsUntil(release.Task, observeToken: true);

        var j = GivenJinagaClient(network);
        var declarer = j.Subscribe(OfficesInCompany, new Company("contoso"), office => { });
        await network.Declared.WaitAsync(Patience);
        var sharer = j.Subscribe(OfficesInCompany, new Company("contoso"), office => { });
        // Give the second caller time to start waiting on the first one's declaration.
        await Task.WhenAny(sharer.Loaded, Task.Delay(TimeSpan.FromMilliseconds(500)));

        declarer.Stop();
        await declarer.Loaded.WaitAsync(Patience);
        release.SetResult(true);

        await sharer.Loaded.WaitAsync(Patience);
        network.FeedsCallCount.Should().Be(1);
        sharer.Stop();
    }

    [Fact]
    public async Task Stop_Twice_ReleasesASharedFeedOnce()
    {
        var network = new DecidedFeedNetwork()
            .Declare("offices", DistributionDecision.Reactive, DistributionDenialCode.PrincipalExcluded);

        var j = GivenJinagaClient(network);
        var first = j.Subscribe(OfficesInCompany, new Company("contoso"), office => { });
        var second = j.Subscribe(OfficesInCompany, new Company("contoso"), office => { });
        await first.Loaded.WaitAsync(Patience);
        await second.Loaded.WaitAsync(Patience);
        var stream = network.StreamsOn("offices").Should().ContainSingle().Subject;

        first.Stop();
        first.Stop();
        stream.CancellationToken.IsCancellationRequested.Should().BeFalse();

        second.Stop();
        stream.CancellationToken.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task Subscribe_AuthorizedWhereAnotherCallerOpenedTheFeedAsPending_WaitsForItsFirstResponse()
    {
        var network = new DecidedFeedNetwork()
            .Declare("offices", DistributionDecision.Reactive, DistributionDenialCode.PrincipalExcluded);

        var j = GivenJinagaClient(network);
        var pending = j.Subscribe(OfficesInCompany, new Company("contoso"), office => { });

        try
        {
            await pending.Loaded.WaitAsync(Patience);

            // A fact has since granted access, so the replicator answers the same feed
            // Authorized. The replicator decides per request, and the stream it opened for
            // the first caller is still open, so it is not opened again.
            network.Redecide("offices", DistributionDecision.Authorized);
            var granted = j.Subscribe(OfficesInCompany, new Company("contoso"), office => { });

            try
            {
                // This caller was authorized, so its load waits for the response that the
                // first caller did not wait for. Nothing will deliver until the test does,
                // so a load that completes inside the window completed on nothing.
                var settled = await Task.WhenAny(granted.Loaded, Task.Delay(TimeSpan.FromSeconds(1)));
                settled.Should().NotBeSameAs(granted.Loaded);
                network.StreamsOn("offices").Should().ContainSingle();

                await network.Deliver("offices", ImmutableList<FactReference>.Empty, "bookmark-1");

                await granted.Loaded.WaitAsync(Patience);
            }
            finally
            {
                granted.Stop();
            }
        }
        finally
        {
            pending.Stop();
        }
    }

    [Fact]
    public async Task Subscribe_StreamDropsWhileAnAuthorizedCallerWaitsOnAPendingFeed_OpensTheStreamAgain()
    {
        var network = new DecidedFeedNetwork()
            .Declare("offices", DistributionDecision.Reactive, DistributionDenialCode.PrincipalExcluded);

        var j = GivenJinagaClient(network);
        var pending = j.Subscribe(OfficesInCompany, new Company("contoso"), office => { });
        await pending.Loaded.WaitAsync(Patience);
        network.Redecide("offices", DistributionDecision.Authorized);
        var granted = j.Subscribe(OfficesInCompany, new Company("contoso"), office => { });

        try
        {
            // Give the second caller time to start waiting on the stream the first one opened.
            await Task.WhenAny(granted.Loaded, Task.Delay(TimeSpan.FromMilliseconds(500)));
            network.Fail("offices", new InvalidOperationException("Simulated dropped connection"));

            // The first caller is still subscribed, so faulting the second one's wait does not
            // end the stream. Both are served by the one that opens next.
            await network.StreamsOpenedOn("offices", 2).WaitAsync(Patience);
            await network.Deliver("offices", ImmutableList<FactReference>.Empty, "bookmark-1");
            await granted.Loaded.WaitAsync(Patience);
        }
        finally
        {
            granted.Stop();
            pending.Stop();
        }
    }

    [Fact]
    public async Task Subscribe_AfterAnEarlierCallerFaultedOnASharedFeed_LoadsOnTheNextResponse()
    {
        var network = new DecidedFeedNetwork()
            .Declare("offices", DistributionDecision.Reactive, DistributionDenialCode.PrincipalExcluded);

        var j = GivenJinagaClient(network);
        var pending = j.Subscribe(OfficesInCompany, new Company("contoso"), office => { });
        await pending.Loaded.WaitAsync(Patience);
        network.Redecide("offices", DistributionDecision.Authorized);
        var faulted = j.Subscribe(OfficesInCompany, new Company("contoso"), office => { });

        try
        {
            // Drop every stream until the second caller has used its retry and faulted.
            await Task.WhenAny(faulted.Loaded, Task.Delay(TimeSpan.FromMilliseconds(500)));
            network.Fail("offices", new InvalidOperationException("Simulated dropped connection"));
            await network.StreamsOpenedOn("offices", 2).WaitAsync(Patience);
            network.Fail("offices", new InvalidOperationException("Simulated dropped connection"));
            Func<Task> load = () => faulted.Loaded.WaitAsync(Patience);
            await load.Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("Simulated dropped connection");

            // The next stream answers, so a caller that arrives now has nothing to fault on.
            await network.StreamsOpenedOn("offices", 3).WaitAsync(Patience);
            await network.Deliver("offices", ImmutableList<FactReference>.Empty, "bookmark-1");
            var next = j.Subscribe(OfficesInCompany, new Company("contoso"), office => { });
            try
            {
                await next.Loaded.WaitAsync(Patience);
            }
            finally
            {
                next.Stop();
            }
        }
        finally
        {
            faulted.Stop();
            pending.Stop();
        }
    }

    [Fact]
    public async Task Subscribe_ReportsEachDecisionOnceForTheCall()
    {
        var network = new DecidedFeedNetwork()
            .Declare("offices", DistributionDecision.Authorized)
            .Declare("photos", DistributionDecision.Reactive, DistributionDenialCode.PrincipalExcluded);

        var j = GivenJinagaClient(network);
        var diagnostics = new List<DistributionDiagnostic>();
        j.OnDistributionDiagnostic += diagnostic =>
        {
            lock (diagnostics)
            {
                diagnostics.Add(diagnostic);
            }
        };

        var observer = j.Subscribe(OfficesInCompany, new Company("contoso"), office => { });

        try
        {
            await network.StreamsOpenedOn("offices", 1).WaitAsync(Patience);
            await network.Deliver("offices", ImmutableList<FactReference>.Empty, "bookmark-1");
            await observer.Loaded.WaitAsync(Patience);

            lock (diagnostics)
            {
                diagnostics.Select(diagnostic => (diagnostic.Feed, diagnostic.Decision))
                    .Should().Equal(
                        ("offices", DistributionDecision.Authorized),
                        ("photos", DistributionDecision.Reactive));
            }
        }
        finally
        {
            observer.Stop();
        }
    }

    [Fact]
    public async Task Dispose_WithAnObserverStillRunning_CancelsTheStreamTheClientOpened()
    {
        var network = new DecidedFeedNetwork()
            .Declare("offices", DistributionDecision.Authorized);

        var j = GivenJinagaClient(network);
        var observer = j.Subscribe(OfficesInCompany, new Company("contoso"), office => { });

        await network.StreamsOpenedOn("offices", 1).WaitAsync(Patience);
        await network.Deliver("offices", ImmutableList<FactReference>.Empty, "bookmark-1");
        await observer.Loaded.WaitAsync(Patience);

        // The observer is never stopped, so nothing releases the feed. Disposing the client
        // is what has to close the stream.
        await j.DisposeAsync();

        network.StreamsOn("offices").Should().NotBeEmpty().And
            .OnlyContain(stream => stream.CancellationToken.IsCancellationRequested);
    }

    [Fact]
    public async Task Dispose_WithAFeedTwoObserversShare_CancelsItsStream()
    {
        var network = new DecidedFeedNetwork()
            .Declare("offices", DistributionDecision.Authorized);

        var j = GivenJinagaClient(network);
        var contoso = new Company("contoso");
        var first = j.Subscribe(OfficesInCompany, contoso, office => { });
        var second = j.Subscribe(OfficesInCompany, contoso, office => { });

        await network.StreamsOpenedOn("offices", 1).WaitAsync(Patience);
        await network.Deliver("offices", ImmutableList<FactReference>.Empty, "bookmark-1");
        await first.Loaded.WaitAsync(Patience);
        await second.Loaded.WaitAsync(Patience);

        await j.DisposeAsync();

        // Two observers hold the one feed, so releasing either leaves its reference count
        // above zero. The unload closes the stream whatever the count.
        network.StreamsOn("offices").Should().ContainSingle().Which
            .CancellationToken.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task Dispose_ThenAnErrorOnTheStream_OpensNoFurtherStream()
    {
        var network = new DecidedFeedNetwork()
            .Declare("offices", DistributionDecision.Authorized);

        var j = GivenJinagaClient(network);
        var observer = j.Subscribe(OfficesInCompany, new Company("contoso"), office => { });

        await network.StreamsOpenedOn("offices", 1).WaitAsync(Patience);
        await network.Deliver("offices", ImmutableList<FactReference>.Empty, "bookmark-1");
        await observer.Loaded.WaitAsync(Patience);

        await j.DisposeAsync();
        int opened = network.StreamsOn("offices").Count;

        // A replicator that drops the connection after the client is gone gets no reconnect.
        network.Fail("offices", new InvalidOperationException("Simulated dropped connection"));

        // Outlast the one second a first reconnect attempt backs off for, and the attempts
        // after it had any been scheduled.
        await Task.Delay(TimeSpan.FromSeconds(2));
        network.StreamsOn("offices").Count.Should().Be(opened);
    }

    [Fact]
    public async Task Dispose_WhileAFeedIsBeingDeclared_OpensNoStreamForIt()
    {
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var network = new DecidedFeedNetwork()
            .Declare("offices", DistributionDecision.Authorized)
            .HoldDeclarationsUntil(release.Task);

        var j = GivenJinagaClient(network);
        var observer = j.Subscribe(OfficesInCompany, new Company("contoso"), office => { });
        await network.Declared.WaitAsync(Patience);

        // The subscription is past the check that refuses a call on an unloaded client, and
        // is waiting on the replicator's answer.
        await j.DisposeAsync();
        await LoadedShouldBeCancelled(observer);

        // The answer that arrives after all opens nothing.
        release.SetResult(true);
        await Task.Delay(TimeSpan.FromMilliseconds(200));
        network.StreamsOn("offices").Should().BeEmpty();
    }

    [Theory]
    [InlineData("answers")]
    [InlineData("fails")]
    [InlineData("hangs")]
    public async Task Dispose_WhileALoadWaitsForItsFirstResponse_CancelsTheLoadWithoutAskingAgain(string afterDispose)
    {
        var network = new DecidedFeedNetwork()
            .Declare("offices", DistributionDecision.Authorized);

        var j = GivenJinagaClient(network);
        var observer = j.Subscribe(OfficesInCompany, new Company("contoso"), office => { });

        await network.StreamsOpenedOn("offices", 1).WaitAsync(Patience);
        observer.Loaded.IsCompleted.Should().BeFalse();

        // What the replicator would say to a further request must not decide how the load
        // ends, because a disposed client makes none.
        network.HoldDeclarationsUntil(afterDispose switch
        {
            "answers" => Task.CompletedTask,
            "fails" => Task.FromException(new HttpRequestException("Simulated lost connection")),
            _ => new TaskCompletionSource<bool>().Task
        });
        await j.DisposeAsync();

        await LoadedShouldBeCancelled(observer);
        network.FeedsCallCount.Should().Be(1);
    }

    [Fact]
    public async Task Dispose_AfterTheLoadHasCompleted_LeavesItCompleted()
    {
        var network = new DecidedFeedNetwork()
            .Declare("offices", DistributionDecision.Authorized);

        var j = GivenJinagaClient(network);
        var observer = j.Subscribe(OfficesInCompany, new Company("contoso"), office => { });

        await network.StreamsOpenedOn("offices", 1).WaitAsync(Patience);
        await network.Deliver("offices", ImmutableList<FactReference>.Empty, "bookmark-1");
        await observer.Loaded.WaitAsync(Patience);

        await j.DisposeAsync();

        observer.Loaded.IsCompletedSuccessfully.Should().BeTrue();
    }

    [Fact]
    public async Task Stop_OnAnObserverWhoseClientIsDisposed_DoesNotThrow()
    {
        var network = new DecidedFeedNetwork()
            .Declare("offices", DistributionDecision.Authorized);

        var j = GivenJinagaClient(network);
        var observer = j.Subscribe(OfficesInCompany, new Company("contoso"), office => { });

        await network.StreamsOpenedOn("offices", 1).WaitAsync(Patience);
        await network.Deliver("offices", ImmutableList<FactReference>.Empty, "bookmark-1");
        await observer.Loaded.WaitAsync(Patience);

        await j.DisposeAsync();

        observer.Invoking(stopping => stopping.Stop()).Should().NotThrow();
    }

    [Fact]
    public async Task Dispose_WithAFactStillQueued_UploadsItBeforeItReturns()
    {
        var network = new DecidedFeedNetwork()
            .Declare("offices", DistributionDecision.Authorized);

        // A persistent store queues a fact for the queue processor rather than posting it
        // as it is saved, and a processing delay longer than the test keeps it queued.
        var j = GivenJinagaClient(network, new PersistentMemoryStore(), new JinagaClientOptions
        {
            QueueProcessingDelay = DelayLongerThanAnyTest
        });
        var observer = j.Subscribe(OfficesInCompany, new Company("contoso"), office => { });

        await network.StreamsOpenedOn("offices", 1).WaitAsync(Patience);
        await network.Deliver("offices", ImmutableList<FactReference>.Empty, "bookmark-1");
        await observer.Loaded.WaitAsync(Patience);

        var fabrikam = await j.Fact(new Company("fabrikam"));
        network.UploadedGraph.FactReferences.Should().BeEmpty();

        await j.DisposeAsync();

        network.UploadedGraph.FactReferences.Should().Contain(ReferenceOf(fabrikam));
    }

    /// <summary>
    /// The load ended without an answer, so a caller that awaits it does not go on as if it
    /// had one. A load that never ends times out here instead.
    /// </summary>
    private static async Task LoadedShouldBeCancelled(IObserver observer)
    {
        await observer.Awaiting(loading => loading.Loaded.WaitAsync(Patience))
            .Should().ThrowAsync<OperationCanceledException>();
        observer.Loaded.IsCanceled.Should().BeTrue();
    }

    private static JinagaClient GivenJinagaClient(INetwork network)
    {
        var options = new JinagaClientOptions();
        return new JinagaClient(new MemoryStore(), network, [], NullLoggerFactory.Instance, options);
    }

    private static JinagaClient GivenJinagaClient(INetwork network, IStore store, JinagaClientOptions options)
    {
        return new JinagaClient(store, network, [], NullLoggerFactory.Instance, options);
    }

    private static FactGraph GraphOf(params object[] facts)
    {
        var collector = new Collector(SerializerCache.Empty, new ConditionalWeakTable<object, FactGraph>());
        foreach (var fact in facts)
        {
            collector.Serialize(fact);
        }
        return collector.Graph;
    }

    private static FactReference ReferenceOf(object fact)
    {
        var collector = new Collector(SerializerCache.Empty, new ConditionalWeakTable<object, FactGraph>());
        return collector.Serialize(fact);
    }

    private class OfficeViewModel
    {
        public Office Office = null!;
        public string Name = null!;
    }

    private class CompanyViewModel
    {
        public List<OfficeViewModel> Offices = new();

        public IObserver Load(JinagaClient j, string identifier)
        {
            var officesInCompany = Given<Company>.Match((company, facts) =>
                from office in facts.OfType<Office>()
                where office.company == company
                where !office.IsClosed

                select new
                {
                    office,
                    names = facts.Observable(
                        from name in facts.OfType<OfficeName>()
                        where name.office == office &&
                            !facts.Any<OfficeName>(next => next.prior.Contains(name))
                        select name.value
                    )
                }
            );

            var company = new Company(identifier);
            var observer = j.Subscribe(officesInCompany, company, projection =>
            {
                var officeViewModel = new OfficeViewModel
                {
                    Office = projection.office
                };
                Offices.Add(officeViewModel);

                projection.names.OnAdded(name =>
                {
                    officeViewModel.Name = name;
                });

                return () =>
                {
                    Offices.Remove(officeViewModel);
                };
            });
            return observer;
        }
    }
}
