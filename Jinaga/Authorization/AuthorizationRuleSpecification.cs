using Jinaga.Facts;
using Jinaga.Projections;
using Jinaga.Services;
using System;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Jinaga
{
    public class AuthorizationRuleSpecification : AuthorizationRule
    {
        private readonly Specification specification;
        private readonly string givenName;
        private readonly string label;
        private readonly GraphSpecification head;
        private readonly Specification? tail;

        /// <summary>
        /// A rule is written once and run on every save of the type it governs, so everything its
        /// evaluation relies on is checked here, where the rule is written.
        /// </summary>
        /// <exception cref="InvalidOperationException">The specification cannot be a rule.</exception>
        public AuthorizationRuleSpecification(Specification specification)
        {
            var wellFormed = WellFormedSpecification.Check(
                specification, "The specification of an authorization rule");
            if (specification.Givens.Count != 1)
            {
                throw new InvalidOperationException(
                    "The specification of an authorization rule must be given a single fact.");
            }
            var given = specification.Givens[0];
            if (!(specification.Projection is SimpleProjection simpleProjection))
            {
                throw new InvalidOperationException(
                    "The specification of an authorization rule must project a single user.");
            }

            // The head is deterministic, and runs on the graph being authorized.
            // The tail seeks successors, and runs on the store.
            var (head, tail) = wellFormed.SplitBeforeFirstSuccessor();

            // The split chooses its pivot by the same conversion, so the only part of the
            // head it cannot settle is a condition the caller put on the given. Converting
            // here is what refuses such a rule where it is written, rather than enforcing
            // less than it states on every save.
            var graphHead = GraphSpecification.From(head, out var reason);
            if (graphHead == null)
            {
                throw new InvalidOperationException(
                    $"The specification of an authorization rule for {given.Label.Type} cannot be evaluated " +
                    $"against the graph being authorized, because {reason}. " +
                    $"Everything the rule reads before its first successor join comes from that graph, " +
                    $"so the condition would not be applied.");
            }

            // A rule runs while its fact is being authorized, before that fact is saved, so a
            // tail given that fact would read nothing and refuse every write. The split moves
            // every predecessor walk from the fact into the head where it soundly can, so what
            // remains is a successor walk from the fact, or a predecessor walk beneath a negative
            // existential condition.
            var name = given.Label.Name;
            if (tail != null && tail.Givens.Any(tailGiven => tailGiven.Label.Name == name))
            {
                var type = given.Label.Type;
                throw new InvalidOperationException(
                    $"The specification of an authorization rule for {type} reads '{name}' from the store: " +
                    $"it seeks successors of '{name}', or walks its predecessors inside a negative existential condition. " +
                    $"'{name}' is the {type} being authorized, which is not yet in the store when the rule runs, so the rule could never admit anyone. " +
                    $"Reach what the rule needs by walking predecessors of '{name}' outside any negative existential condition.");
            }

            // IsAuthorized matches the fact the rule projects against the users available when
            // the fact is saved, so a rule projecting any other type matches nobody and refuses
            // every write it governs. Refusing it here makes such a rule impossible to write,
            // rather than one that denies everyone with nothing pointing at the rule. This check
            // runs last: a rule whose tail reads the given is refused for that reason whatever it
            // projects.
            var projectedType = ProjectedLabelType(specification, simpleProjection.Tag);
            if (projectedType != null && projectedType != UserFact.Type)
            {
                throw new InvalidOperationException(
                    $"The specification of an authorization rule for {given.Label.Type} projects '{simpleProjection.Tag}', " +
                    $"which is a {projectedType}. A rule must project a {UserFact.Type}: the fact it projects is compared " +
                    $"with the users available when the fact is saved, so a rule that projects a {projectedType} " +
                    $"could never admit anyone.");
            }

            this.specification = specification;
            this.givenName = name;
            this.label = simpleProjection.Tag;
            this.head = graphHead;
            this.tail = tail;
        }

        public override string Describe(string type)
        {
            return specification.ToDescriptiveString(1);
        }

        /// <summary>
        /// Runs the rule's specification with the fact as its given, and permits the user if
        /// they are the fact it projects.
        ///
        /// It is the same specification <see cref="Describe"/> prints, so a rule cannot describe
        /// one policy and enforce another. The specification is split before its first successor
        /// join: the head walks predecessors within the graph being authorized, which is not yet
        /// in the store, and the tail runs on the store from where the head left off.
        ///
        /// Admitting any one of the available users is enough, matching the replicator, which
        /// decides from the uploading user and from every key that signed the fact.
        /// </summary>
        internal override async Task<bool> IsAuthorized(
            IStore store,
            FactGraph graph,
            FactReference reference,
            ImmutableList<FactReference> availableUsers,
            CancellationToken cancellationToken)
        {
            // An unauthenticated client holding an unsigned fact satisfies no specification:
            // every one of them projects a user, and there is nobody to match.
            if (availableUsers.IsEmpty)
            {
                return false;
            }

            var headProducts = head.Execute(
                FactReferenceTuple.Empty.Add(givenName, reference), graph);

            var candidates = ImmutableList<FactReference>.Empty;
            if (tail == null)
            {
                candidates = headProducts
                    .Select(product => product.GetFactReference(label))
                    .ToImmutableList();
            }
            else
            {
                foreach (var headProduct in headProducts)
                {
                    var tailTuple = tail.Givens.Aggregate(
                        FactReferenceTuple.Empty,
                        (tuple, tailGiven) => tuple.Add(
                            tailGiven.Label.Name,
                            headProduct.GetFactReference(tailGiven.Label.Name)));
                    var tailProducts = await store
                        .Read(tailTuple, tail, cancellationToken)
                        .ConfigureAwait(false);
                    candidates = candidates.AddRange(tailProducts
                        .Select(product => product.GetFactReference(label)));
                }
            }

            return candidates.Any(candidate => availableUsers.Contains(candidate));
        }

        /// <summary>
        /// The fact type of the label the projection names, or null where the specification does
        /// not declare it. A well-formed specification always does, as its given or as one of its
        /// matches, so the null belongs to <see cref="WellFormedSpecification.Check"/>, which has
        /// already refused that rule, and not to the check above.
        /// </summary>
        private static string? ProjectedLabelType(Specification specification, string label)
        {
            foreach (var given in specification.Givens)
            {
                if (given.Label.Name == label)
                {
                    return given.Label.Type;
                }
            }
            return LabelType(specification.Matches, label);
        }

        // A match declares its unknown, and so does a match inside an existential condition, at
        // any depth. Scope is lexical, so a name declared inside a condition belongs to that
        // condition alone and may be reused outside it: every match at this level is searched
        // before descending into any of their conditions.
        private static string? LabelType(ImmutableList<Match> matches, string label)
        {
            foreach (var match in matches)
            {
                if (match.Unknown.Name == label)
                {
                    return match.Unknown.Type;
                }
            }
            foreach (var match in matches)
            {
                foreach (var condition in match.ExistentialConditions)
                {
                    var type = LabelType(condition.Matches, label);
                    if (type != null)
                    {
                        return type;
                    }
                }
            }
            return null;
        }
    }
}
