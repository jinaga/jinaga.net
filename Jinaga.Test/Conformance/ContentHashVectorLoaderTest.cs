using System.Text.Json;

namespace Jinaga.Test.Conformance;

/// <summary>
/// The refusals of the content-hash vector loader, which the pinned vectors never reach: they
/// are all well formed by construction, so only a synthetic vector exercises them. They are
/// what makes a re-pin that states something new fail loudly instead of passing with the new
/// field unread.
/// </summary>
public class ContentHashVectorLoaderTest
{
    [Fact]
    public void AVectorCarryingAnUnreadFieldIsRefused()
    {
        var refusal = Record.Exception(() => Check(
            @"{ ""name"": ""x"", ""bytes"": ""61"", ""hash"": ""h"", ""algorithm"": ""sha3-512"" }"));

        refusal.Should().BeOfType<NotSupportedException>()
            .Which.Message.Should().Contain("'algorithm'");
    }

    [Fact]
    public void AVectorStatingItsObjectBothWaysIsRefused()
    {
        var refusal = Record.Exception(() => Check(
            @"{ ""name"": ""x"", ""bytes"": ""61"", ""ramp"": 4, ""hash"": ""h"" }"));

        refusal.Should().BeOfType<NotSupportedException>()
            .Which.Message.Should().Contain("both as 'bytes' and as 'ramp'");
    }

    [Fact]
    public void AVectorStatingItsObjectNeitherWayIsRefused()
    {
        var refusal = Record.Exception(() => Check(@"{ ""name"": ""x"", ""hash"": ""h"" }"));

        refusal.Should().BeOfType<NotSupportedException>()
            .Which.Message.Should().Contain("neither 'bytes' nor 'ramp'");
    }

    private static void Check(string json)
    {
        using var document = JsonDocument.Parse(json);
        ContentHashVector.CheckFields("synthetic", document.RootElement);
    }
}
