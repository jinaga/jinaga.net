using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Xunit.Sdk;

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
        if (!Listed.TryGetValue((test, vector), out var listed))
        {
            assert();
            return;
        }
        Expect(Record.Exception(assert), test, vector, listed);
    }

    /// <inheritdoc cref="Check"/>
    public static async Task CheckAsync(string vector, Func<Task> assert, [CallerMemberName] string test = "")
    {
        if (!Listed.TryGetValue((test, vector), out var listed))
        {
            await assert();
            return;
        }
        Expect(await Record.ExceptionAsync(assert), test, vector, listed);
    }

    /// <summary>
    /// Fails when a listed pair passed, and when it failed some other way.
    ///
    /// <para>
    /// Passing means the difference has been fixed, or has moved, and the entry has to go: the
    /// list is the one place that says which pairs disagree, so an entry left behind would
    /// claim a difference the library no longer has.
    /// </para>
    ///
    /// <para>
    /// Failing some other way means the pair is red for a reason the list does not state. A
    /// listed entry would otherwise stand as a licence to fail at all, and a regression
    /// anywhere under the act or the assert would sit behind it unnoticed.
    /// </para>
    /// </summary>
    private static void Expect(Exception? failure, string test, string vector, Disagreement listed)
    {
        failure.Should().NotBeNull(
            "{0} is listed as disagreeing with the vector '{1}', tracked by " +
            "jinaga/jinaga.net#{2}, and it now agrees. Remove the entry from " +
            "KnownDisagreements.",
            test, vector, listed.Issue);
        failure!.Should().BeOfType(listed.Failure,
            "the difference jinaga/jinaga.net#{0} states for the vector '{1}' fails {2} with " +
            "that, and this is a different failure. Either the difference has moved, or " +
            "something the test reaches on the way has regressed behind the entry.",
            listed.Issue, vector, test);
    }

    /// <summary>
    /// The library refuses the specification outright, so there is no answer to compare.
    /// </summary>
    private static readonly Type Refused = typeof(SpecificationException);

    /// <summary>
    /// The library answers, and its answer is not the one the vector states, so the test's own
    /// assertion is what fails.
    /// </summary>
    private static readonly Type Differs = typeof(XunitException);

    /// <summary>
    /// The connectivity check accepts the specification, so
    /// <c>ConnectedSpecification.Disconnect</c> returns nothing and the test cannot form the
    /// refusal message it compares against. The specification's own check rejects it, which is
    /// the difference; the test reaches that as a dereference of the absent disconnection.
    /// </summary>
    private static readonly Type AcceptedAsConnected = typeof(NullReferenceException);

    /// <summary>The issue that tracks a difference, and the failure the difference produces.</summary>
    private record Disagreement(int Issue, Type Failure);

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
    private static readonly ImmutableDictionary<(string Test, string Vector), Disagreement> Listed =
        ImmutableDictionary<(string, string), Disagreement>.Empty
            .Add((nameof(InverseVectorTest.ThePortReducesTheGivenConditions),
                "given-condition-lost"), new Disagreement(TheGivenInsteadOfTheGate, Differs))
            .Add((nameof(InverseVectorTest.ThePortBuildsTheCandidateInversesTheObserverReads),
                "given-condition-lost"), new Disagreement(TheGivenInsteadOfTheGate, Differs))
            .Add((nameof(FeedVectorTest.ThePortBuildsTheFeeds),
                "candidate-taken"), new Disagreement(ReusedLabels, Refused))
            .Add((nameof(FeedVectorTest.ThePortBuildsTheFeeds),
                "candidate-taken-renamed"), new Disagreement(ReusedLabels, Refused))
            .Add((nameof(FeedVectorTest.ThePortBuildsTheFeeds),
                "condition-and-later-match-share-a-name"), new Disagreement(ReusedLabels, Refused))
            .Add((nameof(FeedVectorTest.ThePortBuildsTheFeeds),
                "repeated-label-with-next"), new Disagreement(ReusedLabels, Refused))
            .Add((nameof(FeedVectorTest.ThePortBuildsTheFeeds),
                "repeated-label-without-next"), new Disagreement(ReusedLabels, Refused))
            .Add((nameof(FeedVectorTest.ThePortBuildsTheFeeds),
                "sibling-conditions-share-a-name"), new Disagreement(ReusedLabels, Refused))
            .Add((nameof(FeedVectorTest.TheFeedsDeliverTheExpectedFacts),
                "candidate-taken"), new Disagreement(ReusedLabels, Refused))
            .Add((nameof(FeedVectorTest.TheFeedsDeliverTheExpectedFacts),
                "candidate-taken-renamed"), new Disagreement(ReusedLabels, Refused))
            .Add((nameof(FeedVectorTest.TheFeedsDeliverTheExpectedFacts),
                "condition-and-later-match-share-a-name"), new Disagreement(ReusedLabels, Refused))
            .Add((nameof(FeedVectorTest.TheFeedsDeliverTheExpectedFacts),
                "repeated-label-with-next"), new Disagreement(ReusedLabels, Refused))
            .Add((nameof(FeedVectorTest.TheFeedsDeliverTheExpectedFacts),
                "repeated-label-without-next"), new Disagreement(ReusedLabels, Refused))
            .Add((nameof(FeedVectorTest.TheFeedsDeliverTheExpectedFacts),
                "sibling-conditions-share-a-name"), new Disagreement(ReusedLabels, Refused))
            .Add((nameof(WellFormedVectorTest.TheConnectivityCheckAgreesWithTheOracle),
                "noted-comments-share-a-name"), new Disagreement(ReusedLabels, Differs))
            .Add((nameof(Specifications.FeedBuilderTest.RefusesASpecificationWhoseFeedsWouldBeProducts),
                "noted-comments-share-a-name"), new Disagreement(ReusedLabels, AcceptedAsConnected));
}
