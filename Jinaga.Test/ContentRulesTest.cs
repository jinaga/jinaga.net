using Jinaga.Test.Model.Photos;

namespace Jinaga.Test;

/// <summary>
/// The content section <see cref="ContentRules.Describe"/> produces, and the declarations
/// it refuses to build. A replicator learns which facts carry objects by parsing this text,
/// so the text itself is the contract, and an invalid declaration has to fail where it is
/// written rather than reach a policy file.
/// </summary>
/// <remarks>
/// The expected text is copied from jinaga.js, which is what the replicator's parser reads,
/// rather than derived from the builder that produced it. These tests therefore show that
/// the emitter writes the grammar jinaga 7.0.0 introduced; that jinaga's own parser accepts
/// it is checked by a run against the replicator image, not here.
/// </remarks>
public class ContentRulesTest
{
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

    /// <summary>
    /// The four ways a declaration states a media type, in the four spellings jinaga.js
    /// parses. Before the media-type clause replaced the <c>mediaTypes</c> line, no
    /// declaration could produce the first three blocks, and the fourth carried a
    /// <c>mediaTypes</c> line that jinaga 7.0.0 removed.
    /// </summary>
    [Fact]
    public void DescribesEachFormOfMediaTypeDeclaration()
    {
        var description = ContentRules.Describe(c => c
            .Type<Thumbnail>(
                thumbnail => thumbnail.contentHash,
                1024)
            .Type<Caption>(
                caption => caption.contentHash,
                1048576,
                "application/pdf")
            .Type<Attachment>(
                attachment => attachment.contentHash,
                52428800,
                attachment => attachment.mediaType)
            .Type<Photo>(
                photo => photo.contentHash,
                10485760,
                photo => photo.mediaType,
                "image/jpeg", "image/png", "image/webp"));

        description.ReplaceLineEndings("\n").Should().Be(
            """
            content {
                Photos.Thumbnail {
                    hash contentHash
                    maxBytes 1024
                }
                Photos.Caption {
                    hash contentHash
                    maxBytes 1048576
                    mediaType "application/pdf"
                }
                Photos.Attachment {
                    hash contentHash
                    maxBytes 52428800
                    mediaType field mediaType
                }
                Photos.Photo {
                    hash contentHash
                    maxBytes 10485760
                    mediaType field mediaType in "image/jpeg", "image/png", "image/webp"
                }
            }

            """);
    }

    [Fact]
    public void DescribesEachTypeInTheOrderItWasDeclared()
    {
        var description = ContentRules.Describe(c => c
            .Type<Thumbnail>(thumbnail => thumbnail.contentHash, 262144, "image/jpeg")
            .Type<Photo>(photo => photo.contentHash, 10485760, photo => photo.mediaType));

        description.ReplaceLineEndings("\n").Should().Be(
            """
            content {
                Photos.Thumbnail {
                    hash contentHash
                    maxBytes 262144
                    mediaType "image/jpeg"
                }
                Photos.Photo {
                    hash contentHash
                    maxBytes 10485760
                    mediaType field mediaType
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
            .Type<Photo>(photo => photo.contentHash, maxBytes, photo => photo.mediaType));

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
    public void RefusesAConstantThatIsNotTypeSubtype(string mediaType)
    {
        var declaring = () => ContentRules.Describe(c => c
            .Type<Photo>(photo => photo.contentHash, 10485760, mediaType));

        declaring.Should().Throw<ArgumentException>()
            .WithMessage($"*{mediaType}*");
    }

    [Theory]
    [InlineData("jpeg")]
    [InlineData("image/")]
    [InlineData("image/*")]
    [InlineData("text/plain;charset=utf-8")]
    public void RefusesAListEntryThatIsNotTypeSubtype(string mediaType)
    {
        var declaring = () => ContentRules.Describe(c => c
            .Type<Photo>(photo => photo.contentHash, 10485760, photo => photo.mediaType,
                "image/jpeg", mediaType));

        declaring.Should().Throw<ArgumentException>()
            .WithMessage($"*{mediaType}*");
    }

    [Fact]
    public void RefusesAListThatNamesOneMediaTypeTwice()
    {
        var declaring = () => ContentRules.Describe(c => c
            .Type<Photo>(photo => photo.contentHash, 10485760, photo => photo.mediaType,
                "image/png", "image/png", "image/jpeg"));

        declaring.Should().Throw<ArgumentException>()
            .WithMessage("*Photos.Photo*");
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
            .Type<Photo>(photo => photo.contentHash, 10485760, mediaType));

        description.Should().Contain($"mediaType \"{mediaType}\"");
    }

    [Fact]
    public void RefusesAHashSelectorThatReachesThroughAPredecessor()
    {
        var declaring = () => ContentRules.Describe(c => c
            .Type<Photo>(photo => photo.album.name, 10485760, photo => photo.mediaType));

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
                photo => photo.album.name));

        declaring.Should().Throw<ArgumentException>()
            .WithMessage("*mediaType*");
    }

    [Fact]
    public void RefusesASecondDeclarationOfATypeAlreadyDeclared()
    {
        var declaring = () => ContentRules.Describe(c => c
            .Type<Photo>(photo => photo.contentHash, 10485760, photo => photo.mediaType)
            .Type<Photo>(photo => photo.contentHash, 262144, "image/jpeg"));

        declaring.Should().Throw<ArgumentException>()
            .WithMessage("*Photos.Photo*");
    }
}
