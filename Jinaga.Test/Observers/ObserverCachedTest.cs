using Jinaga.Services;
using Jinaga.Storage;
using Jinaga.Test.Fakes;
using Jinaga.Test.Model;
using Microsoft.Extensions.Logging.Abstractions;
using System.Collections.Generic;
using System.Linq;
using Xunit.Abstractions;

namespace Jinaga.Test.Observers;

/// <summary>
/// What <see cref="IObserver.Cached"/> reports. A view distinguishes a list it knows is
/// empty from one it has never loaded by this value, so it has to answer whether a load
/// of this specification and given has completed on this store before, and not merely
/// whether the store was read.
/// </summary>
public class ObserverCachedTest
{
    private readonly ITestOutputHelper output;

    public ObserverCachedTest(ITestOutputHelper output)
    {
        this.output = output;
    }

    [Fact]
    public async Task Cached_FirstWatchWithNoMatchingFacts_IsFalse()
    {
        var school = new School(Guid.NewGuid());
        var j = GivenJinagaClient(new FakeNetwork(output));

        var courses = new List<Course>();
        var watch = j.Watch(CoursesInSchool, school, course => courses.Add(course));

        try
        {
            (await watch.Cached).Should().BeFalse();
            await watch.Loaded;
            courses.Should().BeEmpty();
        }
        finally
        {
            watch.Stop();
        }
    }

    [Fact]
    public async Task Cached_SecondWatchWithNoMatchingFacts_IsTrue()
    {
        var school = new School(Guid.NewGuid());
        var j = GivenJinagaClient(new FakeNetwork(output));

        var first = j.Watch(CoursesInSchool, school, course => { });
        try
        {
            await first.Loaded;
        }
        finally
        {
            first.Stop();
        }

        var courses = new List<Course>();
        var second = j.Watch(CoursesInSchool, school, course => courses.Add(course));
        try
        {
            (await second.Cached).Should().BeTrue();
            courses.Should().BeEmpty();
        }
        finally
        {
            second.Stop();
        }
    }

    [Fact]
    public async Task Cached_SecondWatchWithMatchingFacts_IsTrue()
    {
        var school = new School(Guid.NewGuid());
        var network = GivenNetworkWithCourses(school, "Computer Science 101");
        var j = GivenJinagaClient(network);

        var first = j.Watch(CoursesInSchool, school, course => { });
        try
        {
            await first.Loaded;
        }
        finally
        {
            first.Stop();
        }

        var courses = new List<Course>();
        var second = j.Watch(CoursesInSchool, school, course => courses.Add(course));
        try
        {
            (await second.Cached).Should().BeTrue();
            courses.Select(c => c.identifier).Should().BeEquivalentTo(
                new[] { "Computer Science 101" });
        }
        finally
        {
            second.Stop();
        }
    }

    [Fact]
    public async Task Cached_SameSpecificationWithADifferentGiven_IsFalse()
    {
        var loaded = new School(Guid.NewGuid());
        var neverLoaded = new School(Guid.NewGuid());
        var j = GivenJinagaClient(new FakeNetwork(output));

        var first = j.Watch(CoursesInSchool, loaded, course => { });
        try
        {
            await first.Loaded;
        }
        finally
        {
            first.Stop();
        }

        var second = j.Watch(CoursesInSchool, neverLoaded, course => { });
        try
        {
            (await second.Cached).Should().BeFalse();
        }
        finally
        {
            second.Stop();
        }
    }

    [Fact]
    public async Task Cached_WithRowsInTheStoreAndNoLoad_IsFalseAndTheRowsAreDelivered()
    {
        var school = new School(Guid.NewGuid());
        var j = GivenJinagaClient(new FakeNetwork(output));
        await j.Fact(new Course(school, "Math 101"));

        var courses = new List<Course>();
        var watch = j.Watch(CoursesInSchool, school, course => courses.Add(course));

        try
        {
            // The store is read before Cached completes, whichever value it has, so the
            // rows the device already holds appear at once even on a first load.
            (await watch.Cached).Should().BeFalse();
            courses.Select(c => c.identifier).Should().BeEquivalentTo(new[] { "Math 101" });
        }
        finally
        {
            watch.Stop();
        }
    }

    [Fact]
    public async Task Cached_False_DeliversALaterFactOnceAndStopLeavesNoListener()
    {
        var school = new School(Guid.NewGuid());
        var j = GivenJinagaClient(new FakeNetwork(output));

        var courses = new List<Course>();
        var watch = j.Watch(CoursesInSchool, school, course => courses.Add(course));

        try
        {
            (await watch.Cached).Should().BeFalse();
            await watch.Loaded;

            await j.Fact(new Course(school, "Math 101"));

            courses.Select(c => c.identifier).Should().BeEquivalentTo(new[] { "Math 101" });
        }
        finally
        {
            watch.Stop();
        }

        await j.Fact(new Course(school, "Math 102"));

        courses.Select(c => c.identifier).Should().BeEquivalentTo(new[] { "Math 101" });
    }

    [Fact]
    public async Task Cached_AfterALoadThatFaulted_IsFalse()
    {
        var school = new School(Guid.NewGuid());
        var network = GivenNetworkWithCourses(school, "Computer Science 101");
        var j = GivenJinagaClient(network);

        // NetworkManager.Fetch retries a single transient failure once, so two
        // consecutive failures are needed to fault the load.
        network.FailNextFetch("courses", new InvalidOperationException("Simulated network failure"));
        network.FailNextFetch("courses", new InvalidOperationException("Simulated network failure"));

        var first = j.Watch(CoursesInSchool, school, course => { });
        try
        {
            (await first.Cached).Should().BeFalse();
            Func<Task> load = async () => await first.Loaded;
            await load.Should().ThrowAsync<InvalidOperationException>();
        }
        finally
        {
            first.Stop();
        }

        var second = j.Watch(CoursesInSchool, school, course => { });
        try
        {
            (await second.Cached).Should().BeFalse();
        }
        finally
        {
            second.Stop();
        }
    }

    [Fact]
    public async Task Cached_AfterALoadWithAReactiveFeed_IsFalse()
    {
        var school = new School(Guid.NewGuid());
        var network = GivenNetworkWithCourses(school, "Computer Science 101");
        // The replicator permits the feed only while a condition holds, so it sent none of
        // its facts and an empty result behind it is not this specification's answer.
        network.ReportDecisions(new FeedDecision
        {
            Feed = "courses",
            Decision = DistributionDecision.Reactive,
            Code = DistributionDenialCode.PrincipalExcluded,
            Reason = "The principal is excluded."
        });
        var j = GivenJinagaClient(network);

        var first = j.Watch(CoursesInSchool, school, course => { });
        try
        {
            await first.Loaded;
        }
        finally
        {
            first.Stop();
        }

        var second = j.Watch(CoursesInSchool, school, course => { });
        try
        {
            (await second.Cached).Should().BeFalse();
        }
        finally
        {
            second.Stop();
        }
    }

    [Fact]
    public async Task Cached_AfterASubscribeThatLoadedPastAPendingFeed_IsFalse()
    {
        var school = new School(Guid.NewGuid());
        // The replicator permits the feed only while a condition holds, so it holds the
        // stream open and sends nothing. The load completes past it rather than waiting for
        // somebody to grant access, and the facts behind it are still unread.
        var network = new DecidedFeedNetwork()
            .Declare("courses", DistributionDecision.Reactive, DistributionDenialCode.PrincipalExcluded);
        var j = GivenJinagaClient(network);

        var first = j.Subscribe(CoursesInSchool, school, course => { });
        try
        {
            await network.StreamsOpenedOn("courses", 1).WaitAsync(Patience);
            await first.Loaded.WaitAsync(Patience);
        }
        finally
        {
            first.Stop();
        }

        var second = j.Subscribe(CoursesInSchool, school, course => { });
        try
        {
            (await second.Cached.WaitAsync(Patience)).Should().BeFalse();
        }
        finally
        {
            second.Stop();
        }
    }

    [Fact]
    public async Task Cached_ForALocalWatch_IsTrue()
    {
        var school = new School(Guid.NewGuid());
        var j = GivenJinagaClient(new FakeNetwork(output));

        // A local watch has nothing to load, so the rows the store holds are the whole
        // answer and there is no state in which it has not been loaded.
        var watch = j.Local.Watch(CoursesInSchool, school, course => (Action)(() => { }));

        try
        {
            (await watch.Cached).Should().BeTrue();
        }
        finally
        {
            watch.Stop();
        }
    }

    private static readonly Specification<School, Course> CoursesInSchool =
        Given<School>.Match((school, facts) =>
            from course in facts.OfType<Course>()
            where course.school == school
            select course
        );

    private FakeNetwork GivenNetworkWithCourses(School school, params string[] identifiers)
    {
        var network = new FakeNetwork(output);
        network.AddFeed("courses", identifiers
            .Select(identifier => (object)new Course(school, identifier))
            .ToArray());
        return network;
    }

    private static JinagaClient GivenJinagaClient(INetwork network)
    {
        var options = new JinagaClientOptions();
        return new JinagaClient(new MemoryStore(), network, [], NullLoggerFactory.Instance, options);
    }

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);
}
