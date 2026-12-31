using Jinaga.Facts;
using Jinaga.Managers;
using Jinaga.Services;
using Jinaga.Storage;
using Jinaga.Test.Fakes;
using Jinaga.Test.Model;
using Microsoft.Extensions.Logging.Abstractions;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;

namespace Jinaga.Test.Managers;

/// <summary>
/// An application hashes facts on its UI thread while observers deserialize results
/// on background threads. On an STA thread, waiting for a lock pumps messages, which
/// runs other UI work in the middle of the caller. So serializing must not wait for
/// deserializing.
/// </summary>
public class SerializeConcurrencyTest
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public void Serialize_NewFactWhileAnotherThreadDeserializes_DoesNotWait()
    {
        var factManager = CreateFactManager();
        var expected = CreateFactManager().Serialize(new Airline("IA")).Last;

        var actual = WhileDeserializing(factManager,
            () => factManager.Serialize(new Airline("IA")).Last);

        actual.Should().Be(expected);
    }

    [Fact]
    public void Serialize_DeserializedFactWhileAnotherThreadDeserializes_DoesNotWait()
    {
        var factManager = CreateFactManager();
        var graph = factManager.Serialize(new Airline("IA"));
        var airline = factManager.Deserialize<Airline>(graph, graph.Last);

        var actual = WhileDeserializing(factManager,
            () => factManager.Serialize(airline).Last);

        actual.Should().Be(graph.Last);
    }

    [Fact]
    public void Serialize_FromManyThreads_ProducesTheSameReferences()
    {
        var factManager = CreateFactManager();
        var expected = ReferencesOfEachType(CreateFactManager());

        var actual = Enumerable.Range(0, 200)
            .AsParallel()
            .WithDegreeOfParallelism(4)
            .Select(_ => ReferencesOfEachType(factManager))
            .ToList();

        actual.Should().OnlyContain(references => references.SequenceEqual(expected));
    }

    private static ImmutableList<FactReference> ReferencesOfEachType(FactManager factManager)
    {
        var airline = new Airline("IA");
        var user = new User("--- PUBLIC KEY ---");
        var passenger = new Passenger(airline, user);
        var facts = new object[]
        {
            airline,
            user,
            new AirlineDay(airline, new DateTime(2026, 12, 30, 0, 0, 0, DateTimeKind.Utc)),
            passenger,
            new PassengerName(passenger, "George", new PassengerName[0])
        };
        return facts
            .Select(fact => factManager.Serialize(fact).Last)
            .ToImmutableList();
    }

    /// <summary>
    /// Runs an action while another thread is held in the middle of a deserialization.
    /// </summary>
    private static T WhileDeserializing<T>(FactManager factManager, Func<T> action)
    {
        var graph = factManager.Serialize(new HeldFact("held"));
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();

        var deserializing = Task.Factory.StartNew(() =>
        {
            HeldFact.WhileConstructing = () =>
            {
                started.Set();
                release.Wait();
            };
            try
            {
                factManager.Deserialize<HeldFact>(graph, graph.Last);
            }
            finally
            {
                HeldFact.WhileConstructing = null;
            }
        }, TaskCreationOptions.LongRunning);

        Task<T> running;
        bool finished;
        try
        {
            started.Wait(Timeout).Should().BeTrue("the deserialization should start");
            running = Task.Factory.StartNew(action, TaskCreationOptions.LongRunning);
            finished = running.Wait(Timeout);
        }
        finally
        {
            release.Set();
            deserializing.Wait(Timeout);
        }

        finished.Should().BeTrue("serializing should not wait for the deserialization");
        return running.Result;
    }

    private static FactManager CreateFactManager()
    {
        var store = new MemoryStore();
        var loggerFactory = NullLoggerFactory.Instance;
        var networkManager = new NetworkManager(
            new SimulatedNetwork(null),
            store,
            loggerFactory,
            (_, _) => Task.CompletedTask,
            new JinagaClientOptions().MaxBatchSize);
        return new FactManager(store, networkManager, ImmutableList<Projections.Specification>.Empty, loggerFactory, 0);
    }

    /// <summary>
    /// A fact whose constructor can hold the thread that deserializes it.
    /// </summary>
    [FactType("Test.Held")]
    internal class HeldFact
    {
        [ThreadStatic]
        public static Action? WhileConstructing;

        public HeldFact(string identifier)
        {
            this.identifier = identifier;
            WhileConstructing?.Invoke();
        }

        public string identifier { get; }
    }
}
