using Jinaga.Facts;
using Jinaga.Services;
using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;

namespace Jinaga
{
    public abstract class AuthorizationRule
    {
        public abstract string Describe(string type);

        /// <summary>
        /// Whether this rule permits any of the available users to author the given fact.
        ///
        /// Several rules may apply to one type; the engine accepts a fact if any of them
        /// permits it, so a rule that does not apply returns false rather than throwing.
        ///
        /// More than one user is available because a replicator decides from the uploading
        /// user and from every key that signed the fact. Admitting any one of them is enough,
        /// so a rule tests the set rather than a single user. An empty set is the
        /// unauthenticated client with an unsigned fact.
        /// </summary>
        internal abstract Task<bool> IsAuthorized(
            IStore store,
            FactGraph graph,
            FactReference reference,
            ImmutableList<FactReference> availableUsers,
            CancellationToken cancellationToken);
    }
}
