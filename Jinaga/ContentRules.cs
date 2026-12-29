using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
using System.Text;
using System.Text.RegularExpressions;
using Jinaga.Content;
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
        /// Declare that a fact type carries an object whose media type is not stated, so a
        /// replica serves it as application/octet-stream and admits any fact of the type.
        /// </summary>
        /// <typeparam name="TFact">The fact type that carries the object</typeparam>
        /// <param name="hash">Names the field that holds the object's content hash</param>
        /// <param name="maxBytes">The largest object this type may carry, at least 1</param>
        /// <returns>A set of content rules including this declaration</returns>
        /// <exception cref="ArgumentException">
        /// If the declaration cannot describe a content-bearing type: a selector that is not a
        /// field of <typeparamref name="TFact"/>, a maximum below one byte, or a second
        /// declaration of a type already declared. The check runs here, where the declaration is
        /// built, so that neither the tool nor the client meets an invalid one.
        /// </exception>
        public ContentRules Type<TFact>(
            Expression<Func<TFact, string>> hash,
            long maxBytes)
            where TFact : class
        {
            return Declare<TFact>(hash, maxBytes, factType => ContentMediaType.Unstated);
        }

        /// <summary>
        /// Declare that a fact type carries an object of one media type, which every object of
        /// the type has, so the fact need not carry it.
        /// </summary>
        /// <typeparam name="TFact">The fact type that carries the object</typeparam>
        /// <param name="hash">Names the field that holds the object's content hash</param>
        /// <param name="maxBytes">The largest object this type may carry, at least 1</param>
        /// <param name="mediaType">The media type of every object of this type, written as type/subtype</param>
        /// <returns>A set of content rules including this declaration</returns>
        /// <exception cref="ArgumentException">
        /// If the declaration cannot describe a content-bearing type: a selector that is not a
        /// field of <typeparamref name="TFact"/>, a maximum below one byte, a media type that is
        /// not written as type/subtype, or a second declaration of a type already declared.
        /// </exception>
        public ContentRules Type<TFact>(
            Expression<Func<TFact, string>> hash,
            long maxBytes,
            string mediaType)
            where TFact : class
        {
            return Declare<TFact>(hash, maxBytes, factType =>
                ContentMediaType.Constant(RequireMediaType(mediaType, factType, nameof(mediaType))));
        }

        /// <summary>
        /// Declare that a fact type carries an object whose media type the fact itself names, so
        /// a replica admits any fact whose field holds a well-formed media type.
        /// </summary>
        /// <typeparam name="TFact">The fact type that carries the object</typeparam>
        /// <param name="hash">Names the field that holds the object's content hash</param>
        /// <param name="maxBytes">The largest object this type may carry, at least 1</param>
        /// <param name="mediaType">Names the field that holds the object's media type</param>
        /// <returns>A set of content rules including this declaration</returns>
        /// <exception cref="ArgumentException">
        /// If the declaration cannot describe a content-bearing type: a selector that is not a
        /// field of <typeparamref name="TFact"/>, a maximum below one byte, or a second
        /// declaration of a type already declared.
        /// </exception>
        public ContentRules Type<TFact>(
            Expression<Func<TFact, string>> hash,
            long maxBytes,
            Expression<Func<TFact, string>> mediaType)
            where TFact : class
        {
            return Declare<TFact>(hash, maxBytes, factType =>
                ContentMediaType.Field(FieldName(mediaType, nameof(mediaType), factType)));
        }

        /// <summary>
        /// Declare that a fact type carries an object whose media type the fact itself names, and
        /// limit it to a list, so a replica admits only a fact whose field holds one of them.
        /// </summary>
        /// <remarks>
        /// The list is written as two media types and any number after them, because a list of
        /// one says nothing the constant form does not say better, and an empty list admits no
        /// object at all. Neither can be written, so neither needs a check.
        /// </remarks>
        /// <typeparam name="TFact">The fact type that carries the object</typeparam>
        /// <param name="hash">Names the field that holds the object's content hash</param>
        /// <param name="maxBytes">The largest object this type may carry, at least 1</param>
        /// <param name="mediaType">Names the field that holds the object's media type</param>
        /// <param name="first">The first media type the field may hold, written as type/subtype</param>
        /// <param name="second">The second media type the field may hold, written as type/subtype</param>
        /// <param name="more">Any further media types the field may hold, each written as type/subtype</param>
        /// <returns>A set of content rules including this declaration</returns>
        /// <exception cref="ArgumentException">
        /// If the declaration cannot describe a content-bearing type: a selector that is not a
        /// field of <typeparamref name="TFact"/>, a maximum below one byte, a media type that is
        /// not written as type/subtype, the same media type listed twice, or a second declaration
        /// of a type already declared.
        /// </exception>
        public ContentRules Type<TFact>(
            Expression<Func<TFact, string>> hash,
            long maxBytes,
            Expression<Func<TFact, string>> mediaType,
            string first,
            string second,
            params string[] more)
            where TFact : class
        {
            return Declare<TFact>(hash, maxBytes, factType =>
            {
                var fieldName = FieldName(mediaType, nameof(mediaType), factType);
                var allowed = new[] { first, second }
                    .Concat(more ?? Array.Empty<string>())
                    .Select(candidate => RequireMediaType(candidate, factType, nameof(first)))
                    .ToImmutableList();
                var duplicate = allowed
                    .GroupBy(candidate => candidate, StringComparer.Ordinal)
                    .FirstOrDefault(group => group.Count() > 1);
                if (duplicate != null)
                {
                    throw new ArgumentException(
                        $"The content declaration of {factType} allows the media type \"{duplicate.Key}\" more than once. " +
                        "List each media type the field may hold once.",
                        nameof(first));
                }
                return ContentMediaType.FieldIn(fieldName, allowed);
            });
        }

        /// <summary>
        /// Build one declaration, checking what every form of it has to satisfy, and read the
        /// media type the form states only once the fact type is known, so that every refusal
        /// names the type being declared.
        /// </summary>
        private ContentRules Declare<TFact>(
            Expression<Func<TFact, string>> hash,
            long maxBytes,
            Func<string, ContentMediaType> mediaTypeOf)
            where TFact : class
        {
            var factType = typeof(TFact).FactTypeName();
            var hashField = FieldName(hash, nameof(hash), factType);

            if (maxBytes < 1)
            {
                throw new ArgumentException(
                    $"The content declaration of {factType} allows at most {maxBytes.ToString(CultureInfo.InvariantCulture)} bytes, " +
                    "which admits no object. Declare a maximum of at least 1 byte.",
                    nameof(maxBytes));
            }

            var mediaType = mediaTypeOf(factType);

            if (declarations.Any(declaration => declaration.FactType == factType))
            {
                throw new ArgumentException(
                    $"The fact type {factType} is already declared to carry content. " +
                    "Declare each content-bearing type once.",
                    nameof(TFact));
            }

            return new ContentRules(declarations.Add(
                new ContentDeclaration(factType, hashField, maxBytes, mediaType)));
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
                declaration.MediaType.AppendClauseTo(description);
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
        /// A media type written as type/subtype, by the same rule the replicator applies. A
        /// declaration the replicator would refuse cannot be built here: were a wider media type
        /// accepted, <see cref="Describe"/> would write a policy file the replicator cannot load.
        /// </summary>
        private static string RequireMediaType(string mediaType, string factType, string parameterName)
        {
            if (string.IsNullOrEmpty(mediaType) || !MediaTypePattern.IsMatch(mediaType))
            {
                throw new ArgumentException(
                    $"The content declaration of {factType} allows the media type \"{mediaType}\", " +
                    "which is not written as type/subtype, as in \"image/jpeg\".",
                    parameterName);
            }
            return mediaType;
        }
    }

    /// <summary>
    /// How a content-bearing fact type states the media type of the object it carries.
    ///
    /// The media type varies in exactly four ways, and this type has one case for each, so a
    /// declaration states one of them and nothing else. There is no state in which a constant
    /// sits beside a field, or a list of allowed types beside no field to read them from.
    /// </summary>
    /// <remarks>
    /// This is the port of <c>MediaTypeDeclaration</c> in jinaga.js's
    /// <c>src/content/contentDeclarations.ts</c>. Both of the derivations a consumer needs are
    /// stated here, so the policy text and an upload's Content-Type descend from this one value:
    /// <see cref="AppendClauseTo"/> writes the clause, and <see cref="Resolve"/> gives the media
    /// type an object is sent as.
    /// </remarks>
    internal abstract class ContentMediaType
    {
        private ContentMediaType()
        {
        }

        /// <summary>
        /// The clause that states this media type, as the last line of a content block. A
        /// declaration that states none writes no line.
        /// </summary>
        internal abstract void AppendClauseTo(StringBuilder description);

        /// <summary>
        /// The media type an object of a fact is sent as, given a reader of the fact's string
        /// fields that answers null where the field holds no text.
        /// </summary>
        internal abstract string Resolve(Func<string, string?> fieldValue);

        /// <summary>
        /// The declaration states no media type, so a replica serves the object as
        /// application/octet-stream and admits any fact of the type.
        /// </summary>
        internal static ContentMediaType Unstated { get; } = new UnstatedMediaType();

        /// <summary>
        /// Every object of the type has this media type, so the fact need not carry it.
        /// </summary>
        internal static ContentMediaType Constant(string mediaType) =>
            new ConstantMediaType(mediaType);

        /// <summary>
        /// The fact names the media type in a field, and any well-formed value is admitted.
        /// </summary>
        internal static ContentMediaType Field(string fieldName) =>
            new FieldMediaType(fieldName);

        /// <summary>
        /// The fact names the media type in a field, and only the listed values are admitted.
        /// </summary>
        internal static ContentMediaType FieldIn(string fieldName, ImmutableList<string> allowed) =>
            new FieldInMediaType(fieldName, allowed);

        private sealed class UnstatedMediaType : ContentMediaType
        {
            internal override void AppendClauseTo(StringBuilder description)
            {
            }

            internal override string Resolve(Func<string, string?> fieldValue) =>
                ContentResult.UnknownMediaType;
        }

        private sealed class ConstantMediaType : ContentMediaType
        {
            private readonly string mediaType;

            internal ConstantMediaType(string mediaType)
            {
                this.mediaType = mediaType;
            }

            internal override void AppendClauseTo(StringBuilder description) =>
                description.AppendLine($"        mediaType \"{mediaType}\"");

            internal override string Resolve(Func<string, string?> fieldValue) => mediaType;
        }

        private class FieldMediaType : ContentMediaType
        {
            protected readonly string fieldName;

            internal FieldMediaType(string fieldName)
            {
                this.fieldName = fieldName;
            }

            internal override void AppendClauseTo(StringBuilder description) =>
                description.AppendLine($"        mediaType field {fieldName}");

            /// <summary>
            /// What the field holds, else application/octet-stream. A fact whose field holds
            /// nothing the replicator admits is refused there, which is the report an
            /// application needs; the client does not withhold it.
            /// </summary>
            internal override string Resolve(Func<string, string?> fieldValue)
            {
                var value = fieldValue(fieldName);
                return string.IsNullOrEmpty(value)
                    ? ContentResult.UnknownMediaType
                    : value!;
            }
        }

        private sealed class FieldInMediaType : FieldMediaType
        {
            private readonly ImmutableList<string> allowed;

            internal FieldInMediaType(string fieldName, ImmutableList<string> allowed)
                : base(fieldName)
            {
                this.allowed = allowed;
            }

            internal override void AppendClauseTo(StringBuilder description)
            {
                var list = string.Join(", ", allowed.Select(mediaType => $"\"{mediaType}\""));
                description.AppendLine($"        mediaType field {fieldName} in {list}");
            }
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
            ContentMediaType mediaType)
        {
            FactType = factType;
            HashField = hashField;
            MaxBytes = maxBytes;
            MediaType = mediaType;
        }

        public string FactType { get; }
        public string HashField { get; }
        public long MaxBytes { get; }
        public ContentMediaType MediaType { get; }
    }
}
