#!/usr/bin/env bash
# Prints the release plan for the repository in the current directory.
#
# A version is one decision taken when a release is cut. This script is where
# that decision is made, and the only place it is made: it reads what changed
# since the latest release tag, the levels the dispatch asked for, and the
# dependency graph, and prints the packages that release, the version each one
# releases at, and the range each of its dependencies is packed with.
#
# Nothing is written here, and every refusal happens here, so a plan that breaks
# a rule is refused before release.yml has written a version, cut a tag or
# pushed a package. The dependency rules are not checked after the fact either:
# the fixed point below raises a dependent's level as it adds it, so a plan that
# would publish an incompatible set cannot be formed.
#
# Usage: plan-release.sh ["Package=level Package=level ..."]
#
# Output, one line per package in project order, each followed by its
# dependencies in project order:
#
#   PACKAGE <project> <package id> <version> <level>
#   DEPENDENCY <project> <dependency project> <dependency package id> <range>
#
# Needs the release tags, which a shallow clone lacks.

set -euo pipefail

script_dir=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
# shellcheck source=versioning-lib.sh
source "$script_dir/versioning-lib.sh"

requested_levels=${1-}

refuse() {
    echo "plan-release: $*" >&2
    exit 1
}

# The levels, ordered, so that two rules asking for different levels combine to
# the higher one.
rank_of() {
    case $1 in
        patch) printf '1\n' ;;
        minor) printf '2\n' ;;
        major) printf '3\n' ;;
    esac
}

tag=$(latest_release_tag)

mapfile -t projects < <(packable_projects)
[ "${#projects[@]}" -gt 0 ] || refuse "no packable project declares a <PackageId>."

declare -A changed=() releases=() level=() version=() requested=()
declare -A dependencies=() dependents=() internals=()

for project in "${projects[@]}"; do
    # With no release tag reachable, nothing has shipped under this scheme, so
    # there is no "since" to read and every packable project is in play.
    if [ -z "$tag" ]; then
        changed[$project]=1
    elif [ -n "$(git diff --name-only "$tag..HEAD" -- "$project/")" ]; then
        changed[$project]=1
    else
        changed[$project]=0
    fi

    dependencies[$project]=$(project_dependencies "$project" | tr '\n' ' ')
    internals[$project]=$(internals_targets "$project" | tr '\n' ' ')
done

# The dependents are the inverse of the references, derived rather than listed.
for project in "${projects[@]}"; do
    for dependency in ${dependencies[$project]}; do
        dependents[$dependency]="${dependents[$dependency]-}$project "
    done
done

# The dispatch's levels. A name that is not a packable project, or a level that
# is not one of the three, is refused naming it.
declare -a requests=()
read -r -a requests <<< "$requested_levels"
for request in "${requests[@]-}"; do
    [ -n "$request" ] || continue
    case $request in
        *=*) ;;
        *) refuse "\"$request\" is not of the form Package=level." ;;
    esac
    name=${request%%=*}
    asked=${request#*=}
    case " ${projects[*]} " in
        *" $name "*) ;;
        *) refuse "\"$name\" is not a packable project. The packable projects are: ${projects[*]}." ;;
    esac
    case $asked in
        patch | minor | major) ;;
        *) refuse "\"$asked\" is not a level. The levels are patch, minor and major." ;;
    esac
    requested[$name]=$asked
done

# Seed: a changed package releases, at patch, or at major when it carries a
# suppression file. build-test.yml already refuses a public API break that
# carries no suppression file, so the file is the one signal of a break at
# release, and the release does not compare the APIs a second time.
for project in "${projects[@]}"; do
    [ "${changed[$project]}" = 1 ] || continue
    releases[$project]=1
    level[$project]=patch
    if [ -f "$(suppression_file "$project")" ]; then
        level[$project]=major
    fi
done

raise() {
    local project=$1 to=$2
    if [ -z "${releases[$project]-}" ]; then
        releases[$project]=1
        level[$project]=$to
        settled=0
        return
    fi
    if [ "$(rank_of "$to")" -gt "$(rank_of "${level[$project]}")" ]; then
        level[$project]=$to
        settled=0
    fi
}

# The dependency rules, to a fixed point. A requested level raises a package
# that is already releasing; it never puts one into the release itself, which is
# what makes a request for a package nothing releases detectable below.
settled=0
while [ "$settled" = 0 ]; do
    settled=1

    for project in "${!requested[@]}"; do
        [ -n "${releases[$project]-}" ] || continue
        raise "$project" "${requested[$project]}"
    done

    for dependency in "${projects[@]}"; do
        [ -n "${releases[$dependency]-}" ] || continue

        for dependent in ${dependents[$dependency]-}; do
            case ${level[$dependency]} in
                # B has to move onto A's new major to be usable with it, and
                # that move forces A's major onto B's consumers.
                major) raise "$dependent" major ;;
                # B's floor on A moves up to A's new minor, so every consumer of
                # B is moved onto it. A B that did not change does not release:
                # the range it was published with already admits A's new minor.
                minor)
                    if [ "${changed[$dependent]}" = 1 ]; then
                        raise "$dependent" minor
                    fi
                    ;;
            esac
        done

        # Internal types carry no versioning promise, so any release of A, a
        # patch included, can break a package A grants its internals to.
        for target in ${internals[$dependency]-}; do
            raise "$target" patch
        done
    done
done

for project in "${!requested[@]}"; do
    if [ -z "${releases[$project]-}" ]; then
        refuse "a level was requested for $project, which did not change since $tag and which no rule releases."
    fi
    file=$(suppression_file "$project")
    if [ -f "$file" ] && [ "${requested[$project]}" != major ]; then
        refuse "${requested[$project]} was requested for $project, which carries $file. A declared API break releases as a major."
    fi
done

# The version a package releases at is the version it declared at the latest
# release tag, bumped at its level, so a project whose declared version already
# moved past the tag is not bumped a second time. A project that declared no
# version at that tag has shipped nothing to move past, and releases at the
# version it declares now.
for project in "${projects[@]}"; do
    [ -n "${releases[$project]-}" ] || continue
    at_tag=""
    [ -n "$tag" ] && at_tag=$(version_at_tag "$tag" "$project")
    if [ -n "$at_tag" ]; then
        version[$project]=$(bump_version "$at_tag" "${level[$project]}")
    else
        version[$project]=$(declared_version "$project")
    fi
    [ -n "${version[$project]}" ] || refuse "$project declares no <VersionPrefix>."
done

# The version a dependency is packed at: the one this plan gives it, or the one
# it declares when this release leaves it alone.
dependency_version() {
    if [ -n "${releases[$1]-}" ]; then
        printf '%s\n' "${version[$1]}"
    else
        declared_version "$1"
    fi
}

released=0
for project in "${projects[@]}"; do
    [ -n "${releases[$project]-}" ] || continue
    released=$((released + 1))
    printf 'PACKAGE %s %s %s %s\n' \
        "$project" "$(package_id "$project")" "${version[$project]}" "${level[$project]}"

    for dependency in ${dependencies[$project]}; do
        at=$(dependency_version "$dependency")
        if [[ " ${internals[$dependency]-} " == *" $project "* ]]; then
            # A package that sees internals pins them exactly. The pin replaces
            # the cap, because a patch of the dependency can break it.
            range="[$at]"
        else
            range="[$at, $(next_major "$at"))"
        fi
        printf 'DEPENDENCY %s %s %s %s\n' \
            "$project" "$dependency" "$(package_id "$dependency")" "$range"
    done
done

if [ "$released" -eq 0 ]; then
    refuse "no packable project has changed since $tag. There is nothing to release."
fi
