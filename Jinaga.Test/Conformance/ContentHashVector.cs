using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Jinaga.Test.Conformance;

/// <summary>
/// A content-hash vector from jinaga-spec, read from the pinned copy under
/// <c>Conformance/ContentHash</c>. See <c>Conformance/README.md</c>.
///
/// <para>
/// jinaga-spec's <c>Policy.hash</c> is abstract and its theorems hold for every hash, so
/// these vectors are where the concrete function is stated: each one gives an object's bytes
/// and the string every library must compute from them. They are a third pin, at their own
/// commit, and a separate loader from <see cref="ConformanceVector"/> and
/// <see cref="ReferenceVector"/>, because a content-hash vector carries no specification, no
/// graph and no <c>expected</c>.
/// </para>
/// </summary>
public class ContentHashVector
{
    private ContentHashVector(string name, ImmutableArray<byte> bytes, string hash)
    {
        Name = name;
        Bytes = bytes;
        Hash = hash;
    }

    public string Name { get; }

    /// <summary>The object, as the bytes the hash is taken of.</summary>
    public ImmutableArray<byte> Bytes { get; }

    /// <summary>The content hash the vector states: base64 of the SHA-512 digest of the bytes.</summary>
    public string Hash { get; }

    public static IEnumerable<object[]> Names() =>
        Directory.GetFiles(VectorDirectory, "*.json")
            .Select(Path.GetFileNameWithoutExtension)
            .OrderBy(name => name, StringComparer.Ordinal)
            .Select(name => new object[] { name! });

    public static ContentHashVector Load(string name)
    {
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(VectorDirectory, name + ".json")));
        var root = json.RootElement;
        CheckFields(name, root);
        return new ContentHashVector(name, ReadBytes(name, root), root.GetProperty("hash").GetString()!);
    }

    private static readonly string[] VectorFields = { "name", "description", "bytes", "ramp", "hash" };

    /// <summary>
    /// Refuses a vector carrying a field this loader does not read, and one that does not say
    /// what its object is in exactly one of the two ways jinaga-spec's <c>vectors/README.md</c>
    /// allows. A re-pin that adds a field states something no test here reads, so it fails
    /// loudly rather than passing unnoticed.
    /// </summary>
    /// <remarks>
    /// Internal rather than private so that <see cref="ContentHashVectorLoaderTest"/> can put
    /// a synthetic vector through it. The pinned vectors are all well formed by construction,
    /// so nothing else here would ever exercise a refusal.
    /// </remarks>
    internal static void CheckFields(string name, JsonElement json)
    {
        var unknown = json.EnumerateObject()
            .Select(field => field.Name)
            .Where(field => !VectorFields.Contains(field))
            .ToImmutableList();
        if (!unknown.IsEmpty)
        {
            throw new NotSupportedException(
                $"The content-hash vector '{name}' carries the field(s) " +
                $"{string.Join(", ", unknown.Select(field => $"'{field}'"))}, which the " +
                "content-hash vector loader does not read. Extend it, and say in " +
                "Conformance/README.md which test reads the field.");
        }

        bool hasBytes = json.TryGetProperty("bytes", out _);
        bool hasRamp = json.TryGetProperty("ramp", out _);
        if (hasBytes == hasRamp)
        {
            throw new NotSupportedException(
                $"The content-hash vector '{name}' states its object " +
                (hasBytes ? "both as 'bytes' and as 'ramp'" : "as neither 'bytes' nor 'ramp'") +
                ". jinaga-spec's vectors/README.md gives a vector one or the other.");
        }
    }

    /// <summary>
    /// The object the vector states: <c>bytes</c> as hex, or <c>ramp</c> as a length, whose
    /// byte <c>i</c> is <c>i mod 256</c>. The ramp is how jinaga-spec states an object too
    /// large to inline, which is the only way a vector reaches past one read of a stream.
    /// </summary>
    private static ImmutableArray<byte> ReadBytes(string name, JsonElement json)
    {
        if (json.TryGetProperty("ramp", out var ramp))
        {
            int length = ramp.GetInt32();
            var bytes = ImmutableArray.CreateBuilder<byte>(length);
            for (int i = 0; i < length; i++)
            {
                bytes.Add((byte)(i % 256));
            }
            return bytes.MoveToImmutable();
        }

        string hex = json.GetProperty("bytes").GetString()!;
        if (hex.Length % 2 != 0)
        {
            throw new NotSupportedException(
                $"The content-hash vector '{name}' states 'bytes' as {hex.Length} hex " +
                "characters, which is not a whole number of bytes.");
        }
        var decoded = ImmutableArray.CreateBuilder<byte>(hex.Length / 2);
        for (int i = 0; i < hex.Length; i += 2)
        {
            decoded.Add(byte.Parse(hex.Substring(i, 2), System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture));
        }
        return decoded.MoveToImmutable();
    }

    private static string VectorDirectory =>
        Path.Combine(AppContext.BaseDirectory, "Conformance", "ContentHash");
}
