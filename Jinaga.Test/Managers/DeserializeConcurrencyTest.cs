using Jinaga.Facts;
using Jinaga.Managers;
using Jinaga.Products;
using Jinaga.Projections;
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
/// Deserializing runs the constructors of the application's facts and projections. If one
/// thread waited for another to finish, a UI thread would wait for application code, and on
/// an STA thread that wait runs other UI work in the middle of the caller.
/// </summary>
public class DeserializeConcurrencyTest
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public void Deserialize_WhileAnotherThreadDeserializes_DoesNotWait()
    {
        var factManager = CreateFactManager();
        var graph = factManager.Serialize(new Airline("IA"));

        var actual = WhileDeserializing(factManager,
            () => factManager.Deserialize<Airline>(graph, graph.Last));

        actual.Should().Be(new Airline("IA"));
    }

    [Fact]
    public void DeserializeProducts_WhileAnotherThreadDeserializes_DoesNotWait()
    {
        var factManager = CreateFactManager();
        var graph = factManager.Serialize(new Airline("IA"));

        var actual = WhileDeserializing(factManager,
            () => DeserializeProduct<Airline>(factManager, graph));

        actual.Should().Be(new Airline("IA"));
    }

    [Fact]
    public void Deserialize_WhileAnotherThreadDeserializesProducts_DoesNotWait()
    {
        var factManager = CreateFactManager();
        var graph = factManager.Serialize(new Airline("IA"));
        var held = factManager.Serialize(new HeldFact("held"));

        var actual = WhileHeld(
            () => DeserializeProduct<HeldFact>(factManager, held),
            () => factManager.Deserialize<Airline>(graph, graph.Last));

        actual.Should().Be(new Airline("IA"));
    }

    [Fact]
    public void Deserialize_FromManyThreads_ProducesTheSameFacts()
    {
        var airline = new Airline("IA");
        var user = new User("--- PUBLIC KEY ---");
        var passenger = new Passenger(airline, user);
        var expected = new PassengerName(passenger, "George", new PassengerName[0]);
        var graph = CreateFactManager().Serialize(expected);

        // Each manager starts with an empty cache, so the threads race to fill it.
        for (int i = 0; i < 20; i++)
        {
            var factManager = CreateFactManager();
            var actual = Enumerable.Range(0, 20)
                .AsParallel()
                .WithDegreeOfParallelism(4)
                .Select(n => n % 2 == 0
                    ? factManager.Deserialize<PassengerName>(graph, graph.Last)
                    : DeserializeProduct<PassengerName>(factManager, graph))
                .Select(name => (name.value, name.passenger, factManager.Serialize(name).Last))
                .ToList();

            actual.Should().OnlyContain(name =>
                name.Equals(ValueTuple.Create(expected.value, expected.passenger, graph.Last)));
        }
    }

    private static T DeserializeProduct<T>(FactManager factManager, FactGraph graph)
    {
        var product = Product.Empty.With("fact", new SimpleElement(graph.Last));
        var results = factManager.DeserializeProductsFromGraph(
            graph,
            new SimpleProjection("fact", typeof(T)),
            ImmutableList.Create(product),
            typeof(T),
            "",
            null);
        return (T)results.Single().Projection;
    }

    /// <summary>
    /// Runs an action while another thread is held in the middle of a deserialization.
    /// </summary>
    private static T WhileDeserializing<T>(FactManager factManager, Func<T> action)
    {
        var graph = factManager.Serialize(new HeldFact("held"));
        return WhileHeld(() => factManager.Deserialize<HeldFact>(graph, graph.Last), action);
    }

    private static T WhileHeld<T>(Func<HeldFact> deserialize, Func<T> action)
    {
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
                deserialize();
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

        finished.Should().BeTrue("deserializing should not wait for another deserialization");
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
    [FactType("Test.HeldWhileDeserializing")]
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
