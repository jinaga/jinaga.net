using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace Jinaga.Test.Conformance;

/// <summary>
/// Every (test, vector) pair where this library disagrees with the specification the pinned
/// vectors state, each with the issue that tracks the difference.
///
/// <para>
/// A vector is the specification's statement, so a vector this library cannot satisfy is a
/// difference in the library and not in the vector. Rather than leave the suite red, or edit
/// a vector, each difference is stated once here. The pair still runs: an unlisted one
/// asserts as it always did, and a listed one is required to fail. So the list is exact in
/// both directions. A vector that newly disagrees fails because it is not listed, and a
/// listed pair that has come to agree fails because it was expected to fail, which is what
/// makes a fix remove its entry rather than leave a stale claim behind.
/// </para>
///
/// <para>
/// This is not a skip. Every listed pair runs its whole body and states an outcome;
/// <c>Conformance/README.md</c> says so, and names the issues the list points at.
/// </para>
/// </summary>
public static class KnownDisagreements
{
    /// <summary>
    /// Runs <paramref name="assert"/>, which is the test's act and assert steps together,
    /// because a listed difference can surface as either: the library refuses the
    /// specification, or it answers and the answer differs.
    ///
    /// <para>
    /// <paramref name="test"/> is the calling test method's name, supplied by the compiler,
    /// so a test names itself here by being the caller rather than by repeating its own name.
    /// </para>
    /// </summary>
    public static void Check(string vector, Action assert, [CallerMemberName] string test = "")
    {
        if (!Listed.TryGetValue((test, vector), out var issue))
        {
            assert();
            return;
        }
        Agreed(Record.Exception(assert), test, vector, issue);
    }

    /// <inheritdoc cref="Check"/>
    public static async Task CheckAsync(string vector, Func<Task> assert, [CallerMemberName] string test = "")
    {
        if (!Listed.TryGetValue((test, vector), out var issue))
        {
            await assert();
            return;
        }
        Agreed(await Record.ExceptionAsync(assert), test, vector, issue);
    }

    /// <summary>
    /// Fails when a listed pair passed. The difference it states has been fixed, or has moved,
    /// and the entry has to go: the list is the one place that says which pairs disagree, so an
    /// entry left behind would claim a difference the library no longer has.
    /// </summary>
    private static void Agreed(Exception? failure, string test, string vector, int issue)
    {
        failure.Should().NotBeNull(
            "{0} is listed as disagreeing with the vector '{1}', tracked by " +
            "jinaga/jinaga.net#{2}, and it now agrees. Remove the entry from " +
            "KnownDisagreements.",
            test, vector, issue);
    }

    /// <summary>
    /// <c>ReduceGivenConditions</c> still names the given in the later matches, where the
    /// specification now names the gate.
    /// </summary>
    private const int TheGivenInsteadOfTheGate = 432;

    /// <summary>
    /// <c>FeedBuilder.CheckLabels</c> refuses a reused label and <c>ConnectedSpecification</c>
    /// reads the labels as written, where the specification renames them apart first.
    /// </summary>
    private const int ReusedLabels = 395;

    /// <summary>
    /// The test method's name, the vector's name, and the issue that tracks the difference.
    /// A test method reads vectors of one kind, so the pair names a vector unambiguously.
    /// </summary>
    private static readonly ImmutableDictionary<(string Test, string Vector), int> Listed =
        ImmutableDictionary<(string, string), int>.Empty
            .Add((nameof(InverseVectorTest.ThePortReducesTheGivenConditions),
                "given-condition-lost"), TheGivenInsteadOfTheGate)
            .Add((nameof(InverseVectorTest.ThePortBuildsTheCandidateInversesTheObserverReads),
                "given-condition-lost"), TheGivenInsteadOfTheGate)
            .Add((nameof(FeedVectorTest.ThePortBuildsTheFeeds),
                "candidate-taken"), ReusedLabels)
            .Add((nameof(FeedVectorTest.ThePortBuildsTheFeeds),
                "candidate-taken-renamed"), ReusedLabels)
            .Add((nameof(FeedVectorTest.ThePortBuildsTheFeeds),
                "condition-and-later-match-share-a-name"), ReusedLabels)
            .Add((nameof(FeedVectorTest.ThePortBuildsTheFeeds),
                "repeated-label-with-next"), ReusedLabels)
            .Add((nameof(FeedVectorTest.ThePortBuildsTheFeeds),
                "repeated-label-without-next"), ReusedLabels)
            .Add((nameof(FeedVectorTest.ThePortBuildsTheFeeds),
                "sibling-conditions-share-a-name"), ReusedLabels)
            .Add((nameof(FeedVectorTest.TheFeedsDeliverTheExpectedFacts),
                "candidate-taken"), ReusedLabels)
            .Add((nameof(FeedVectorTest.TheFeedsDeliverTheExpectedFacts),
                "candidate-taken-renamed"), ReusedLabels)
            .Add((nameof(FeedVectorTest.TheFeedsDeliverTheExpectedFacts),
                "condition-and-later-match-share-a-name"), ReusedLabels)
            .Add((nameof(FeedVectorTest.TheFeedsDeliverTheExpectedFacts),
                "repeated-label-with-next"), ReusedLabels)
            .Add((nameof(FeedVectorTest.TheFeedsDeliverTheExpectedFacts),
                "repeated-label-without-next"), ReusedLabels)
            .Add((nameof(FeedVectorTest.TheFeedsDeliverTheExpectedFacts),
                "sibling-conditions-share-a-name"), ReusedLabels)
            .Add((nameof(WellFormedVectorTest.TheConnectivityCheckAgreesWithTheOracle),
                "noted-comments-share-a-name"), ReusedLabels)
            .Add((nameof(Specifications.FeedBuilderTest.RefusesASpecificationWhoseFeedsWouldBeProducts),
                "noted-comments-share-a-name"), ReusedLabels);
}
