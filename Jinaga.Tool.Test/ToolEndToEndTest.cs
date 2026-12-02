namespace Jinaga.Tool.Test;

/// <summary>
/// Runs the built tool against the build output of Jinaga.Tool.TestLibrary, a
/// class library built with default settings. These are the issue's acceptance
/// criteria as the author meets them, in a process of their own.
/// </summary>
public class ToolEndToEndTest
{
    [Theory]
    [InlineData("authorization", "authorization {")]
    [InlineData("distribution", "distribution {")]
    [InlineData("purge", "purge {")]
    [InlineData("policy", "authorization {")]
    public void PrintsRulesFromAClassLibraryBuiltWithDefaultSettings(string target, string expected)
    {
        RequireADependencyOutsideTheBuildOutput();

        var output = ToolProcess.Run(null, "print", target, BuildOutput.RulesAssemblyPath);

        output.Should().Contain(expected);
        output.Should().NotContain("Could not");
    }

    /// <summary>
    /// The content section a replicator reads to learn which facts carry objects. The text
    /// is the contract jinaga.js's RuleSet parser reads, so it is spelled out here rather
    /// than derived from the builder that produced it.
    /// </summary>
    private const string ContentSection =
        """
        content {
            Photos.Photo {
                hash contentHash
                maxBytes 10485760
                mediaTypes "image/jpeg", "image/png", "image/webp"
                mediaType mediaType
            }
        }
        """;

    [Fact]
    public void EndsThePolicyWithTheContentSectionOfAConfigThatDeclaresIt()
    {
        var output = ToolProcess.Run(null, "print", "policy", BuildOutput.ContentAssemblyPath);

        output.Should().Contain("authorization {");
        output.Should().Contain("purge {");
        output.ReplaceLineEndings("\n").Trim().Should().EndWith(ContentSection);
        output.Should().NotContain("Could not");
    }

    [Fact]
    public void PrintsTheContentSectionOnItsOwn()
    {
        var output = ToolProcess.Run(null, "print", "content", BuildOutput.ContentAssemblyPath);

        output.ReplaceLineEndings("\n").Trim().Should().Be(ContentSection);
        output.Should().NotContain("Could not");
    }

    /// <summary>
    /// A JinagaConfig that declares no Content describes the policy it always did: the
    /// three rule sections and nothing after them. Each expected section is what the tool
    /// prints for that rule on its own, so neither side of the assertion is a snapshot
    /// kept by hand, and the policy ending at the purge section is what would fail if the
    /// content read appended anything to a config that declares none.
    /// </summary>
    [Fact]
    public void LeavesThePolicyOfAConfigThatDeclaresNoContentUnchanged()
    {
        RequireADependencyOutsideTheBuildOutput();

        var policy = Printed("policy");

        policy.Should().StartWith(Printed("authorization"));
        policy.Should().Contain(Printed("distribution"));
        policy.Should().EndWith(Printed("purge"));
        policy.Should().NotContain("content {");
    }

    /// <summary>
    /// What the tool prints for one target against the rules library, with the line
    /// endings of the machine that ran it normalized and the newline Console.WriteLine
    /// added taken off.
    /// </summary>
    private static string Printed(string target) =>
        ToolProcess.Run(null, "print", target, BuildOutput.RulesAssemblyPath)
            .ReplaceLineEndings("\n")
            .Trim();

    [Fact]
    public void ReadsTheRulesBeforeDeployingThem()
    {
        RequireADependencyOutsideTheBuildOutput();

        // Port 9 discards, so the deployment itself fails. What it fails at is
        // the point: reaching the endpoint at all means the rules were read out
        // of a class library whose dependencies are not beside it.
        var output = ToolProcess.Run(
            null, "deploy", "authorization", BuildOutput.RulesAssemblyPath,
            "http://127.0.0.1:9/policy", "secret");

        output.Should().NotContain("Could not load file or assembly");
        output.Should().NotContain("Could not find the assembly");
    }

    [Fact]
    public void PrintsRulesFromOutputThatCarriesItsOwnDependencies()
    {
        using var directory = new TemporaryDirectory();
        using var packagesFolder = new TemporaryDirectory();
        var rulesAssemblyPath = BuildOutput.CopyRulesLibraryOutput(directory.Path);

        // The layout an application, or a library with
        // CopyLocalLockFileAssemblies, produces: every dependency beside the
        // rules assembly. The empty packages folder leaves nowhere else to look.
        var resolver = new RulesAssemblyDependencyResolver(BuildOutput.RulesAssemblyPath);
        foreach (var name in resolver.PackagedAssemblyNames)
        {
            var path = resolver.Resolve(name);
            if (path != null)
            {
                File.Copy(path, directory.Combine(Path.GetFileName(path)), true);
            }
        }

        var output = ToolProcess.Run(packagesFolder.Path, "print", "authorization", rulesAssemblyPath);

        output.Should().Contain("authorization {");
        output.Should().NotContain("Could not");
    }

    [Fact]
    public void NamesThePackageThePathsTriedAndTheRemedyWhenItIsRestoredNowhere()
    {
        using var directory = new TemporaryDirectory();
        using var packagesFolder = new TemporaryDirectory();
        var rulesAssemblyPath = BuildOutput.CopyRulesLibraryOutput(directory.Path);

        var output = ToolProcess.Run(packagesFolder.Path, "print", "authorization", rulesAssemblyPath);

        output.Should().NotContain("authorization {");
        output.Should().Contain("Could not find the assembly");
        output.Should().Contain(packagesFolder.Path, "the error should name the path it tried");
        output.Should().Contain("CopyLocalLockFileAssemblies");
    }

    [Fact]
    public void NamesTheProjectDependencyTakenAwayFromTheBuildOutput()
    {
        using var directory = new TemporaryDirectory();
        var rulesAssemblyPath = BuildOutput.CopyRulesLibraryOutput(directory.Path);
        var jinaga = directory.Combine("Jinaga.dll");
        File.Delete(jinaga);

        var output = ToolProcess.Run(null, "print", "authorization", rulesAssemblyPath);

        output.Should().Contain("Could not find the assembly Jinaga,");
        output.Should().Contain(jinaga, "the error should name the path it tried");
        output.Should().Contain("CopyLocalLockFileAssemblies");
    }

    /// <summary>
    /// Guards every test that runs against the rules library's own build
    /// output. If that output ever carried the whole dependency closure, those
    /// tests would pass without the tool resolving anything.
    /// </summary>
    private static void RequireADependencyOutsideTheBuildOutput()
    {
        var resolver = new RulesAssemblyDependencyResolver(BuildOutput.RulesAssemblyPath);

        resolver.PackagedAssemblyNames
            .Where(name => !File.Exists(Path.Combine(BuildOutput.RulesLibraryDirectory, name + ".dll")))
            .Should().NotBeEmpty(
                "Jinaga.Tool.TestLibrary is built without CopyLocalLockFileAssemblies, so the " +
                "tool has to resolve at least one of its dependencies from the packages folder");
    }
}
