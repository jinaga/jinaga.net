using System.Linq;
using Jinaga.Storage;
using Jinaga.Test.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace Jinaga.Test.Users;
public class SingleUsePrincipalTest
{
    private ITestOutputHelper output;

    public SingleUsePrincipalTest(ITestOutputHelper output)
    {
        this.output = output;
    }

    [Fact]
    public async Task ShouldCreateSingleUsePrincipal()
    {
        var jinagaClient = JinagaTest.Create();
        await jinagaClient.SingleUse(principal =>
        {
            principal.publicKey.Should().StartWith("-----BEGIN PUBLIC KEY-----");
            return Task.FromResult(0);
        });
    }

    [Fact]
    public async Task ShouldSignFactsCreatedBySingleUsePrincipal()
    {
        var fakeNetwork = GivenFakeNetwork();
        var jinagaClient = GivenJinagaClient(fakeNetwork);
        var publicKey = await jinagaClient.SingleUse(async principal =>
        {
            await jinagaClient.Fact(new Environment(principal, "Production"));
            return principal.publicKey;
        });

        var uploadedEnvironment = fakeNetwork.UploadedGraph.FactReferences
            .Where(factReference => factReference.Type == "Enterprise.Environment")
            .Select(fakeNetwork.UploadedGraph.GetFact)
            .Should().ContainSingle().Subject;

        var environmentSignature = fakeNetwork.UploadedGraph.GetSignatures(uploadedEnvironment.Reference)
            .Should().ContainSingle().Subject;
        
        environmentSignature.PublicKey.Should().Be(publicKey);
    }

    [Fact]
    public async Task ShouldUploadThePrincipalsSignatureWhileAUserIsLoggedIn()
    {
        // The replicator accepts a fact on the signature of the principal that signed it,
        // whoever uploads it, so the logged-in user's session must not change what is sent.
        var fakeNetwork = GivenFakeNetwork();
        var identity = new FakeIdentitySource();
        fakeNetwork.CurrentUser = () => identity.CurrentUser;
        var options = new JinagaClientOptions { HttpAuthenticationProvider = identity };
        var jinagaClient = new JinagaClient(new MemoryStore(), fakeNetwork, [], NullLoggerFactory.Instance, options);
        var loggedIn = new User("---LOGGED-IN---");
        identity.SetCurrentUser(loggedIn);

        var publicKey = await jinagaClient.SingleUse(async principal =>
        {
            await jinagaClient.Fact(new Environment(principal, "Production"));
            return principal.publicKey;
        });
        await jinagaClient.Push();

        var uploadedEnvironment = fakeNetwork.UploadedGraph.FactReferences
            .Where(factReference => factReference.Type == "Enterprise.Environment")
            .Select(fakeNetwork.UploadedGraph.GetFact)
            .Should().ContainSingle().Subject;

        fakeNetwork.UploadedGraph.GetSignatures(uploadedEnvironment.Reference)
            .Should().ContainSingle()
            .Which.PublicKey.Should().Be(publicKey);
        fakeNetwork.UploadedUnderUsers.Should().Contain(loggedIn);
    }

    private FakeNetwork GivenFakeNetwork()
    {
        return new FakeNetwork(output);
    }

    private JinagaClient GivenJinagaClient(FakeNetwork fakeNetwork)
    {
        var options = new JinagaClientOptions();
        return new JinagaClient(new MemoryStore(), fakeNetwork, [], NullLoggerFactory.Instance, options);
    }
}

[FactType("Enterprise.Environment")]
internal record Environment(User creator, string identifier);
