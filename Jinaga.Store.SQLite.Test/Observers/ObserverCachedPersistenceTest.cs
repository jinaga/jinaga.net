using Jinaga.Store.SQLite.Test.Fakes;
using Jinaga.Store.SQLite.Test.Model;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace Jinaga.Store.SQLite.Test.Observers;

/// <summary>
/// What <see cref="IObserver.Cached"/> reports over a store that outlives the client.
/// The record of an earlier load is in the store, so a client created over a store a
/// previous client loaded reports a loaded specification as cached.
/// </summary>
public class ObserverCachedPersistenceTest : SQLiteTest
{
    private readonly ITestOutputHelper output;

    public ObserverCachedPersistenceTest(ITestOutputHelper output)
    {
        this.output = output;
    }

    [Fact]
    public async Task Cached_FirstWatchOverAFreshStore_IsFalse()
    {
        var contoso = new Company("contoso");
        var j = GivenJinagaClient(new FakeNetwork(output), DatabasePath);

        var watch = j.Watch(OfficesInCompany, contoso, office => { });
        try
        {
            (await watch.Cached).Should().BeFalse();
        }
        finally
        {
            watch.Stop();
        }
    }

    [Fact]
    public async Task Cached_AfterTheClientIsRecreatedOverTheSameStore_IsTrue()
    {
        var contoso = new Company("contoso");
        var dallasOffice = new Office(contoso, new City("Dallas"));

        var firstNetwork = new FakeNetwork(output);
        firstNetwork.AddFeed("offices", new object[] { dallasOffice });
        var first = GivenJinagaClient(firstNetwork, DatabasePath);

        var firstWatch = first.Watch(OfficesInCompany, contoso, office => { });
        try
        {
            (await firstWatch.Cached).Should().BeFalse();
            await firstWatch.Loaded;
        }
        finally
        {
            firstWatch.Stop();
        }
        await first.DisposeAsync();

        // A new client over the same database. The record of the load it finds there is
        // the one the first client wrote.
        var second = GivenJinagaClient(new FakeNetwork(output), DatabasePath);

        var offices = new List<Office>();
        var secondWatch = second.Watch(OfficesInCompany, contoso, office => offices.Add(office));
        try
        {
            (await secondWatch.Cached).Should().BeTrue();
            offices.Should().ContainSingle().Which.Should().Be(dallasOffice);
        }
        finally
        {
            secondWatch.Stop();
        }
    }

    private static readonly Specification<Company, Office> OfficesInCompany =
        Given<Company>.Match((company, facts) =>
            from office in facts.OfType<Office>()
            where office.company == company
            select office
        );

    private JinagaClient GivenJinagaClient(FakeNetwork network, string databasePath)
    {
        var options = new JinagaClientOptions();
        return Track(new JinagaClient(new SQLiteStore(databasePath, NullLoggerFactory.Instance), network, [], NullLoggerFactory.Instance, options));
    }
}
