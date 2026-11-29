using System.Collections.Immutable;

namespace Jinaga.Facts
{
    /// <summary>
    /// The fact that stands for the holder of a key pair.
    /// </summary>
    /// <remarks>
    /// A <c>Jinaga.User</c> has one field and no predecessors, so content addressing makes its
    /// reference a function of its public key alone. That is what lets a signature name its
    /// signer without a lookup. The derivation lives here so that every place needing it
    /// computes the same reference: two spellings of this construction would be two hashes for
    /// one user, which reads as an authorization failure rather than as a mismatch.
    /// </remarks>
    internal static class UserFact
    {
        /// <summary>
        /// The fact type of <see cref="User"/>, as the store records it.
        /// </summary>
        public const string Type = "Jinaga.User";

        /// <summary>
        /// The user holding the given public key.
        /// </summary>
        public static Fact FromPublicKey(string publicKey)
        {
            return Fact.Create(
                Type,
                ImmutableList.Create(new Field("publicKey", new FieldValueString(publicKey))),
                ImmutableList<Predecessor>.Empty);
        }
    }
}
