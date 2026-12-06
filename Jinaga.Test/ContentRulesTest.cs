using Jinaga.Test.Model.Photos;

namespace Jinaga.Test;

/// <summary>
/// The content section <see cref="ContentRules.Describe"/> produces, and the declarations
/// it refuses to build. A replicator learns which facts carry objects by parsing this text,
/// so the text itself is the contract, and an invalid declaration has to fail where it is
/// written rather than reach a policy file.
/// </summary>
public class ContentRulesTest
{
    private static readonly string[] ImageMediaTypes = { "image/jpeg", "image/png", "image/webp" };

    [Fact]
    public void DescribesAnEmptySetOfContentRules()
    {
        var description = ContentRules.Describe(c => c);

        description.ReplaceLineEndings("\n").Should().Be(
            """
            content {
            }

            """);
    }

    [Fact]
    public void DescribesADeclarationThatNamesTheMediaTypeField()
    {
        var description = ContentRules.Describe(c => c
            .Type<Photo>(
                photo => photo.contentHash,
                10485760,
                ImageMediaTypes,
                photo => photo.mediaType));

        description.ReplaceLineEndings("\n").Should().Be(
            """
            content {
                Photos.Photo {
                    hash contentHash
                    maxBytes 10485760
                    mediaTypes "image/jpeg", "image/png", "image/webp"
                    mediaType mediaType
                }
            }

            """);
    }

    [Fact]
    public void OmitsTheMediaTypeLineOfADeclarationThatNamesNoSuchField()
    {
        var description = ContentRules.Describe(c => c
            .Type<Thumbnail>(
                thumbnail => thumbnail.contentHash,
                262144,
                new[] { "image/jpeg" }));

        description.ReplaceLineEndings("\n").Should().Be(
            """
            content {
                Photos.Thumbnail {
                    hash contentHash
                    maxBytes 262144
                    mediaTypes "image/jpeg"
                }
            }

            """);
    }

    [Fact]
    public void DescribesEachTypeInTheOrderItWasDeclared()
    {
        var description = ContentRules.Describe(c => c
            .Type<Thumbnail>(thumbnail => thumbnail.contentHash, 262144, new[] { "image/jpeg" })
            .Type<Photo>(photo => photo.contentHash, 10485760, ImageMediaTypes));

        description.ReplaceLineEndings("\n").Should().Be(
            """
            content {
                Photos.Thumbnail {
                    hash contentHash
                    maxBytes 262144
                    mediaTypes "image/jpeg"
                }
                Photos.Photo {
                    hash contentHash
                    maxBytes 10485760
                    mediaTypes "image/jpeg", "image/png", "image/webp"
                }
            }

            """);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void RefusesAMaximumThatAdmitsNoObject(long maxBytes)
    {
        var declaring = () => ContentRules.Describe(c => c
            .Type<Photo>(photo => photo.contentHash, maxBytes, ImageMediaTypes));

        declaring.Should().Throw<ArgumentException>()
            .WithMessage("*Photos.Photo*");
    }

    [Fact]
    public void RefusesADeclarationThatAllowsNoMediaType()
    {
        var declaring = () => ContentRules.Describe(c => c
            .Type<Photo>(photo => photo.contentHash, 10485760, Array.Empty<string>()));

        declaring.Should().Throw<ArgumentException>()
            .WithMessage("*Photos.Photo*");
    }

    [Theory]
    [InlineData("jpeg")]
    [InlineData("image/")]
    [InlineData("/jpeg")]
    [InlineData("image/vnd/jpeg")]
    [InlineData("image jpeg")]
    [InlineData("image/\"jpeg")]
    [InlineData("image/*")]
    [InlineData("text/plain;charset=utf-8")]
    [InlineData("image/a\\b")]
    [InlineData("image/(jpeg)")]
    [InlineData("-image/jpeg")]
    [InlineData("image/-jpeg")]
    public void RefusesAMediaTypeThatIsNotTypeSubtype(string mediaType)
    {
        var declaring = () => ContentRules.Describe(c => c
            .Type<Photo>(photo => photo.contentHash, 10485760, new[] { mediaType }));

        declaring.Should().Throw<ArgumentException>()
            .WithMessage($"*{mediaType}*");
    }

    [Theory]
    [InlineData("image/jpeg")]
    [InlineData("image/svg+xml")]
    [InlineData("application/vnd.api+json")]
    [InlineData("application/x-www-form-urlencoded")]
    [InlineData("application/x.foo!bar#baz$qux&quux^corge_grault")]
    public void DescribesAMediaTypeTheReplicatorAccepts(string mediaType)
    {
        var description = ContentRules.Describe(c => c
            .Type<Photo>(photo => photo.contentHash, 10485760, new[] { mediaType }));

        description.Should().Contain($"mediaTypes \"{mediaType}\"");
    }

    [Fact]
    public void RefusesAHashSelectorThatReachesThroughAPredecessor()
    {
        var declaring = () => ContentRules.Describe(c => c
            .Type<Photo>(photo => photo.album.name, 10485760, ImageMediaTypes));

        declaring.Should().Throw<ArgumentException>()
            .WithMessage("*hash*");
    }

    [Fact]
    public void RefusesAMediaTypeSelectorThatReachesThroughAPredecessor()
    {
        var declaring = () => ContentRules.Describe(c => c
            .Type<Photo>(
                photo => photo.contentHash,
                10485760,
                ImageMediaTypes,
                photo => photo.album.name));

        declaring.Should().Throw<ArgumentException>()
            .WithMessage("*mediaType*");
    }

    [Fact]
    public void RefusesASecondDeclarationOfATypeAlreadyDeclared()
    {
        var declaring = () => ContentRules.Describe(c => c
            .Type<Photo>(photo => photo.contentHash, 10485760, ImageMediaTypes)
            .Type<Photo>(photo => photo.contentHash, 262144, new[] { "image/jpeg" }));

        declaring.Should().Throw<ArgumentException>()
            .WithMessage("*Photos.Photo*");
    }
}
