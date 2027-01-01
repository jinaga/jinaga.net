using Jinaga.Facts;
using Jinaga.Projections;
using Jinaga.Serialization;
using Jinaga.Services;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Xunit.Abstractions;

namespace Jinaga.Test.Fakes;
internal class FakeFeed
{
    public string Name { get; set; } = null!;
    public Fact[] Facts { get; set; } = null!;
    public int Delay { get; set; }
}
internal class FakeNetwork : INetwork
{
    private SerializerCache serializerCache = SerializerCache.Empty;
    private ITestOutputHelper output;
    private readonly List<FakeFeed> feeds = new();
    private readonly Dictionary<FactReference, Fact> factByFactReference = new();
    private readonly Dictionary<string, Queue<Exception>> faultsByFeed = new();
    private string finalBookmark = "done";

#pragma warning disable CS0067
    public event INetwork.AuthenticationStateChanged? OnAuthenticationStateChanged;
#pragma warning restore CS0067

    public FactGraph UploadedGraph { get; private set; } = FactGraph.Empty;

    /// <summary>
    /// Reads the user who is logged in. A test that sets this gets an entry in
    /// <see cref="UploadedUnderUsers"/> for every upload, so it can show which
    /// identity a fact was sent under rather than only that it was sent.
    /// </summary>
    public Func<User?>? CurrentUser { get; set; }

    private readonly List<User?> uploadedUnderUsers = new();

    /// <summary>
    /// The user who was logged in at each upload, in order. An entry is null
    /// where nobody was.
    /// </summary>
    public IReadOnlyList<User?> UploadedUnderUsers => uploadedUnderUsers;
    public ImmutableList<Fact> UploadedFacts => UploadedGraph.FactReferences.Select(UploadedGraph.GetFact).ToImmutableList();

    /// <summary>
    /// The specifications the client asked for feeds with, in order, exactly as it handed
    /// them over. A test that cares what reaches the wire takes one of these rather than
    /// rebuilding a specification of its own.
    /// </summary>
    public List<(FactReferenceTuple givenTuple, Specification specification)> RequestedFeeds { get; } = new();

    public FakeNetwork(ITestOutputHelper output)
    {
        this.output = output;
    }

    public void AddFeed(string name, object[] facts, int delay = 0)
    {
        var collector = new Collector(serializerCache, new());
        foreach (var fact in facts)
        {
            collector.Serialize(fact);
        }
        serializerCache = collector.SerializerCache;
        var graph = collector.Graph;
        var serializedFacts = graph.FactReferences
            .Select(graph.GetFact)
            .ToArray();
        foreach (var fact in serializedFacts)
        {
            if (!factByFactReference.ContainsKey(fact.Reference))
            {
                factByFactReference.Add(fact.Reference, fact);
            }
        }

        // If the network already has the feed, then replace it.
        // Bump the bookmark to force a reload.
        var existingFeed = feeds.SingleOrDefault(f => f.Name == name);
        if (existingFeed != null)
        {
            feeds.Remove(existingFeed);
            finalBookmark = Guid.NewGuid().ToString();
        }
        feeds.Add(new FakeFeed
        {
            Name = name,
            Facts = serializedFacts,
            Delay = delay
        });
    }

    public Task<(FactGraph graph, UserProfile profile)> Login(CancellationToken cancellationToken)
    {
        throw new NotImplementedException();
    }

    /// <summary>
    /// Causes the next call to FetchFeed for the given feed to throw the given
    /// exception, simulating a transient network failure. Subsequent calls
    /// succeed normally.
    /// </summary>
    public void FailNextFetch(string feed, Exception exception)
    {
        if (!faultsByFeed.TryGetValue(feed, out var queue))
        {
            queue = new Queue<Exception>();
            faultsByFeed[feed] = queue;
        }
        queue.Enqueue(exception);
    }

    private ImmutableList<FeedDecision>? reportedDecisions = null;

    /// <summary>
    /// Reports these decisions instead of authorizing every feed, as a replicator applying
    /// a distribution policy would. A feed the replicator denied is not among the feeds it
    /// returns, so a denial is given here and not through <see cref="AddFeed"/>.
    /// </summary>
    public void ReportDecisions(params FeedDecision[] decisions)
    {
        reportedDecisions = decisions.ToImmutableList();
    }

    public Task<(ImmutableList<string> feeds, ImmutableList<FeedDecision> decisions)> Feeds(FactReferenceTuple givenTuple, Specification specification, CancellationToken cancellationToken)
    {
        RequestedFeeds.Add((givenTuple, specification));
        var feedNames = feeds.Select(feed => feed.Name).ToImmutableList();
        if (reportedDecisions == null)
        {
            return Task.FromResult(FakeFeedDecisions.AuthorizeAll(feedNames));
        }
        return Task.FromResult((feedNames, reportedDecisions));
    }

    public async Task<(ImmutableList<FactReference> references, string bookmark)> FetchFeed(string feed, string bookmark, CancellationToken cancellationToken)
    {
        if (faultsByFeed.TryGetValue(feed, out var queue) && queue.Count > 0)
        {
            throw queue.Dequeue();
        }
        if (bookmark == finalBookmark)
        {
            return (ImmutableList<FactReference>.Empty, finalBookmark);
        }
        var fakeFeed = feeds.Single(f => f.Name == feed);
        var references = fakeFeed.Facts
            .Select(fact => fact.Reference)
            .ToImmutableList();
        if (fakeFeed.Delay > 0)
        {
            await Task.Delay(fakeFeed.Delay);
        }
        return (references, finalBookmark);
    }

    public void StreamFeed(string feed, string bookmark, CancellationToken cancellationToken, Func<ImmutableList<FactReference>, string, Task> onResponse, Action<Exception> onError)
    {
        if (bookmark == finalBookmark)
        {
            onResponse(ImmutableList<FactReference>.Empty, finalBookmark);
            return;
        }
        var fakeFeed = feeds.Single(f => f.Name == feed);
        var references = fakeFeed.Facts
            .Select(fact => fact.Reference)
            .ToImmutableList();
        if (fakeFeed.Delay > 0)
        {
            Task.Run(async () =>
            {
                await Task.Delay(fakeFeed.Delay);
                await onResponse(references, finalBookmark);
            });
        }
        else
        {
            onResponse(references, finalBookmark);
        }
    }

    public Task<FactGraph> Load(ImmutableList<FactReference> factReferences, CancellationToken cancellationToken)
    {
        string references = string.Join(",\n", factReferences.Select(r => $"  {r}"));
        output.WriteLine($"Load {factReferences.Count} facts:\n{references}");
        var graph = FactGraph.Empty;

        foreach (var factReference in factReferences)
        {
            graph = AddFact(graph, factReference);
        }

        return Task.FromResult(graph);
    }

    private FactGraph AddFact(FactGraph graph, FactReference factReference)
    {
        var fact = factByFactReference[factReference];
        foreach (var predecessor in fact.Predecessors)
        {
            foreach (var predecessorReference in predecessor.AllReferences)
            {
                graph = AddFact(graph, predecessorReference);
            }
        }
        graph = graph.Add(new FactEnvelope(fact, ImmutableList<FactSignature>.Empty));
        return graph;
    }

    public Task Save(FactGraph graph, CancellationToken cancellationToken)
    {
        uploadedUnderUsers.Add(CurrentUser?.Invoke());
        UploadedGraph = UploadedGraph.AddGraph(graph);
        return Task.CompletedTask;
    }
}
