#!/usr/bin/env bash
# Commits the versions apply-release-plan.sh wrote and tags the commit, in the
# repository in the current directory. Prints the tag, and nothing else, on
# standard output. Pushes nothing.
#
# The tag is annotated and its message carries the plan. The plan cannot be
# derived again once the tag exists, because the planner reads what changed
# since the latest release tag, so the tag is where a later run reads it from.
# read-release-plan.sh is the other half.
#
# Usage: commit-release.sh <plan file>

set -euo pipefail

plan_file=${1:?usage: commit-release.sh <plan file>}

day=$(date -u +%Y%m%d)
# N is one higher than the highest index already on this date, or 1.
highest=$(git tag --list "$day.*" \
    | grep -E '^[0-9]{8}\.[0-9]+$' \
    | sed "s/^$day\.//" \
    | sort -n \
    | tail -n 1 || true)
tag="$day.$(( ${highest:-0} + 1 ))"

# --update stages the version edits and the deleted suppression files, and
# nothing else.
git add --update
git commit --quiet -m "Release $tag"
{
    printf 'Release %s\n\n' "$tag"
    cat "$plan_file"
} | git tag --annotate --file=- "$tag"

printf '%s\n' "$tag"
