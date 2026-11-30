#!/usr/bin/env bash
# Refuses a pull request that writes a version.
#
# A version is one decision taken when a release is cut, and release.yml takes
# it: plan-release.sh derives each package's new version from what changed since
# the latest release tag and the levels the dispatch asked for, and the release
# commit writes them. A pull request that also writes one is a second place the
# decision is made, so this check refuses it.
#
# It compares against the pull request's merge base, not against the latest
# release tag, for two reasons. `main` carries the versions the last release
# wrote, which are not this pull request's edit. And the release commit pushed
# to `main` edits every <VersionPrefix> it plans, which a comparison with the
# tag would refuse.
#
# Only the MSBuild files MSBuild evaluates are read, and only a <VersionPrefix>
# element in them. A script or a document that mentions the property by name
# declares no version, and refusing those would make this check unable to tell a
# version from a sentence about one.
#
# A declared API break is still a pull request's to make: it commits a
# CompatibilitySuppressions.xml beside the project, and the release reads that
# file as the signal to bump the project's major.

set -euo pipefail

cd "$(dirname "$0")/../.."

event=${GITHUB_EVENT_NAME-}
base=${GITHUB_BASE_REF-}

if [ "$event" = push ]; then
    echo "This is a push. The release commit writes every version it plans, so"
    echo "there is nothing to check here."
    exit 0
fi

if [ -z "$base" ]; then
    echo "No base ref is set, so there is no merge base to compare against."
    echo "This check refuses a version written by a pull request, and nothing else."
    exit 0
fi

base_ref=""
for candidate in "origin/$base" "$base"; do
    if git rev-parse --verify --quiet "$candidate" >/dev/null; then
        base_ref=$candidate
        break
    fi
done

if [ -z "$base_ref" ]; then
    echo "FAIL neither origin/$base nor $base is a ref in this clone, so the merge"
    echo "     base cannot be found. A full-history checkout is what provides it."
    exit 1
fi

merge_base=$(git merge-base "$base_ref" HEAD)
echo "Comparing against the merge base with $base_ref, $merge_base."
echo

failed=0

while read -r file; do
    [ -n "$file" ] || continue
    # `[-+][^-+]` keeps the diff's own +++ and --- headers out of the match, and
    # the closing tag keeps a mention of the property out of it.
    changes=$(git diff -U0 "$merge_base..HEAD" -- "$file" \
        | grep -E '^[-+][^-+].*<VersionPrefix>[^<]*</VersionPrefix>' || true)
    [ -n "$changes" ] || continue

    echo "FAIL $file changes a <VersionPrefix>:"
    printf '%s\n' "$changes" | sed 's/^/     /'
    failed=1
done < <(git diff --name-only "$merge_base..HEAD" -- '*.csproj' '*.props' '*.targets')

if [ "$failed" -ne 0 ]; then
    echo
    echo "Restore the version this pull request found. release.yml sets versions,"
    echo "from the plan .github/scripts/plan-release.sh derives when a release is"
    echo "cut. To declare an intended API break, commit a"
    echo "CompatibilitySuppressions.xml beside the project instead: the release"
    echo "reads it as the signal to bump that project's major."
    exit 1
fi

echo "No <VersionPrefix> is changed by this pull request."
