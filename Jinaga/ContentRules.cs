using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
using System.Text;
using System.Text.RegularExpressions;
using Jinaga.Repository;

namespace Jinaga
{
    /// <summary>
    /// The fact types that carry an object, and the limits on the objects they carry.
    ///
    /// A replicator refuses an upload for a type it has not been told about, so an
    /// application declares its content-bearing types once, in its JinagaConfig, and
    /// both the policy the tool deploys and the <see cref="JinagaClientOptions.Content"/>
    /// the client is created with read that one builder.
    /// </summary>
    public class ContentRules
    {
        public static ContentRules Empty = new ContentRules(ImmutableList<ContentDeclaration>.Empty);

        private readonly ImmutableList<ContentDeclaration> declarations;

        internal ContentRules(ImmutableList<ContentDeclaration> declarations)
        {
            this.declarations = declarations;
        }

        /// <summary>
        /// Declare that a fact type carries an object.
        /// </summary>
        /// <typeparam name="TFact">The fact type that carries the object</typeparam>
        /// <param name="hash">Names the field that holds the object's content hash</param>
        /// <param name="maxBytes">The largest object this type may carry, at least 1</param>
        /// <param name="mediaTypes">The media types this type may carry, at least one, each written as type/subtype</param>
        /// <param name="mediaType">Names the field that holds the object's media type, where the type carries one</param>
        /// <returns>A set of content rules including this declaration</returns>
        /// <exception cref="ArgumentException">
        /// If the declaration cannot describe a content-bearing type: a selector that is
        /// not a field of <typeparamref name="TFact"/>, a maximum below one byte, no media
        /// type or one that is not written as type/subtype, or a second declaration of a
        /// type already declared. The check runs here, where the declaration is built, so
        /// that neither the tool nor the client meets an invalid one.
        /// </exception>
        public ContentRules Type<TFact>(
            Expression<Func<TFact, string>> hash,
            long maxBytes,
            IEnumerable<string> mediaTypes,
            Expression<Func<TFact, string>>? mediaType = null)
            where TFact : class
        {
            var factType = typeof(TFact).FactTypeName();
            var hashField = FieldName(hash, nameof(hash), factType);
            var mediaTypeField = mediaType == null
                ? null
                : FieldName(mediaType, nameof(mediaType), factType);

            if (maxBytes < 1)
            {
                throw new ArgumentException(
                    $"The content declaration of {factType} allows at most {maxBytes.ToString(CultureInfo.InvariantCulture)} bytes, " +
                    "which admits no object. Declare a maximum of at least 1 byte.",
                    nameof(maxBytes));
            }

            var allowedMediaTypes = mediaTypes == null
                ? ImmutableList<string>.Empty
                : mediaTypes.ToImmutableList();
            if (allowedMediaTypes.IsEmpty)
            {
                throw new ArgumentException(
                    $"The content declaration of {factType} allows no media type, " +
                    "which admits no object. Declare at least one, as in \"image/jpeg\".",
                    nameof(mediaTypes));
            }
            var malformed = allowedMediaTypes.FirstOrDefault(candidate => !IsMediaType(candidate));
            if (malformed != null)
            {
                throw new ArgumentException(
                    $"The content declaration of {factType} allows the media type \"{malformed}\", " +
                    "which is not written as type/subtype, as in \"image/jpeg\".",
                    nameof(mediaTypes));
            }

            if (declarations.Any(declaration => declaration.FactType == factType))
            {
                throw new ArgumentException(
                    $"The fact type {factType} is already declared to carry content. " +
                    "Declare each content-bearing type once.",
                    nameof(TFact));
            }

            return new ContentRules(declarations.Add(
                new ContentDeclaration(factType, hashField, maxBytes, allowedMediaTypes, mediaTypeField)));
        }

        /// <summary>
        /// The declaration of a content-bearing fact type, or null when the type was not
        /// declared to carry an object.
        /// </summary>
        /// <remarks>
        /// Declarations are keyed by fact type name, which is the name the policy's content
        /// section states and the replicator addresses an object by, so a client looking up the
        /// type of a fact it holds and a replicator reading the policy resolve the same key.
        /// </remarks>
        internal ContentDeclaration? DeclarationFor(string factType)
        {
            return declarations.FirstOrDefault(declaration => declaration.FactType == factType);
        }

        /// <summary>
        /// Compose sets of content rules.
        /// </summary>
        /// <param name="builder">A function that declares content-bearing types</param>
        /// <returns>The composed set of content rules</returns>
        public ContentRules With(Func<ContentRules, ContentRules> builder)
        {
            return builder(this);
        }

        /// <summary>
        /// Describe a set of content rules as the content section of a policy, which a
        /// replicator reads to learn which facts carry objects and what those objects
        /// may be.
        /// </summary>
        /// <param name="builder">A function that declares content-bearing types</param>
        /// <returns>The content section of a policy</returns>
        public static string Describe(Func<ContentRules, ContentRules> builder)
        {
            var contentRules = builder(ContentRules.Empty);
            return contentRules.SaveToDescription();
        }

        private string SaveToDescription()
        {
            var description = new StringBuilder();
            description.AppendLine("content {");
            foreach (var declaration in declarations)
            {
                description.AppendLine($"    {declaration.FactType} {{");
                description.AppendLine($"        hash {declaration.HashField}");
                description.AppendLine($"        maxBytes {declaration.MaxBytes.ToString(CultureInfo.InvariantCulture)}");
                var mediaTypes = string.Join(", ", declaration.MediaTypes.Select(mediaType => $"\"{mediaType}\""));
                description.AppendLine($"        mediaTypes {mediaTypes}");
                if (declaration.MediaTypeField != null)
                {
                    description.AppendLine($"        mediaType {declaration.MediaTypeField}");
                }
                description.AppendLine("    }");
            }
            description.AppendLine("}");
            return description.ToString();
        }

        /// <summary>
        /// Reads the name of the field a selector names. The selector has to name a field
        /// of the fact itself: a path through a predecessor names a field of another fact,
        /// which is not where the replicator looks.
        /// </summary>
        private static string FieldName<TFact>(
            Expression<Func<TFact, string>> selector,
            string parameterName,
            string factType)
        {
            if (selector == null)
            {
                throw new ArgumentException(
                    $"The content declaration of {factType} names no {parameterName} field.",
                    parameterName);
            }
            if (!(selector.Body is MemberExpression member) ||
                !(member.Expression is ParameterExpression parameter) ||
                parameter != selector.Parameters[0])
            {
                throw new ArgumentException(
                    $"The {parameterName} of the content declaration of {factType} is not a field of that fact. " +
                    $"Name one directly, as in fact => fact.{parameterName}, rather than a path through a predecessor.",
                    parameterName);
            }
            return member.Member.Name;
        }

        /// <summary>
        /// The media types the replicator accepts: a type and a subtype that each start with
        /// a letter or a digit and continue with letters, digits, or one of
        /// <c>!#$&amp;^_.+-</c>, which is the restricted name of RFC 6838.
        /// </summary>
        /// <remarks>
        /// This is the pattern jinaga.js applies in <c>src/content/contentDeclarations.ts</c>,
        /// written with <c>\A</c> and <c>\z</c> rather than <c>^</c> and <c>$</c> because
        /// .NET's <c>$</c> also matches before a trailing newline, which that pattern does not
        /// admit.
        /// </remarks>
        private static readonly Regex MediaTypePattern = new Regex(
            @"\A[A-Za-z0-9][A-Za-z0-9!#$&^_.+-]*/[A-Za-z0-9][A-Za-z0-9!#$&^_.+-]*\z",
            RegexOptions.CultureInvariant);

        /// <summary>
        /// Whether a media type is written as type/subtype, by the same rule the replicator
        /// applies. A declaration the replicator would refuse cannot be built here: were a
        /// wider media type accepted, <see cref="Describe"/> would write a policy file the
        /// replicator cannot load.
        /// </summary>
        private static bool IsMediaType(string mediaType)
        {
            return !string.IsNullOrEmpty(mediaType) && MediaTypePattern.IsMatch(mediaType);
        }
    }

    /// <summary>
    /// One content-bearing fact type, as declared.
    /// </summary>
    internal class ContentDeclaration
    {
        public ContentDeclaration(
            string factType,
            string hashField,
            long maxBytes,
            ImmutableList<string> mediaTypes,
            string? mediaTypeField)
        {
            FactType = factType;
            HashField = hashField;
            MaxBytes = maxBytes;
            MediaTypes = mediaTypes;
            MediaTypeField = mediaTypeField;
        }

        public string FactType { get; }
        public string HashField { get; }
        public long MaxBytes { get; }
        public ImmutableList<string> MediaTypes { get; }
        public string? MediaTypeField { get; }
    }
}
