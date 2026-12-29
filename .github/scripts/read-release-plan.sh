#!/usr/bin/env bash
# Prints the plan a release tag carries, in the form plan-release.sh printed it,
# so that a release whose publish failed can be packed and published again.
#
# Refuses a name that is not a release tag, a tag that does not exist, and a tag
# that carries no plan: one made by hand, or cut before commit-release.sh.
#
# Usage: read-release-plan.sh <tag>

set -euo pipefail

script_dir=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
# shellcheck source=versioning-lib.sh
source "$script_dir/versioning-lib.sh"

tag=${1:?usage: read-release-plan.sh <tag>}

refuse() {
    echo "read-release-plan: $*" >&2
    exit 1
}

[[ $tag =~ $RELEASE_TAG_PATTERN ]] || refuse "\"$tag\" is not of the form YYYYMMDD.N."
git rev-parse --verify --quiet "refs/tags/$tag" > /dev/null \
    || refuse "there is no tag $tag."

plan=$(git for-each-ref --format='%(contents)' "refs/tags/$tag" \
    | grep -E '^(PACKAGE|DEPENDENCY) ' || true)
[ -n "$plan" ] || refuse "the tag $tag carries no release plan, so there is nothing to publish from it."

printf '%s\n' "$plan"
