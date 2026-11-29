using Jinaga.Facts;
using Jinaga.Services;
using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;

namespace Jinaga
{
    public class AuthorizationRuleAny : AuthorizationRule
    {
        public AuthorizationRuleAny()
        {
        }

        public override string Describe(string type)
        {
            return $"    any {type}\n";
        }

        /// <summary>Permits everyone, including an unauthenticated client.</summary>
        internal override Task<bool> IsAuthorized(
            IStore store,
            FactGraph graph,
            FactReference reference,
            ImmutableList<FactReference> availableUsers,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(true);
        }
    }
}
