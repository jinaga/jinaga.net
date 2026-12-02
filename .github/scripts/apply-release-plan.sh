#!/usr/bin/env bash
# Carries out a plan that plan-release.sh printed, in the repository in the
# current directory. Decides nothing: every version it writes comes from the
# plan it is given.
#
# Usage: apply-release-plan.sh <plan file>
#
# It writes each package's new <VersionPrefix>, and deletes the
# CompatibilitySuppressions.xml of each package releasing at major, because the
# break that file records is the break this release ships.
#
# It writes nothing else. The dependency ranges on the plan's DEPENDENCY lines
# reach the packages at pack time, through pack-planned-packages.sh, so no
# project file carries one.

set -euo pipefail

script_dir=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
# shellcheck source=versioning-lib.sh
source "$script_dir/versioning-lib.sh"

plan_file=${1:?usage: apply-release-plan.sh <plan file>}

while read -r kind a b c d; do
    case $kind in
    PACKAGE)
        project=$a
        version=$c
        level=$d
        csproj=$(project_file "$project")

        sed -i "s|<VersionPrefix>[^<]*</VersionPrefix>|<VersionPrefix>$version</VersionPrefix>|" "$csproj"
        # Read it back out of the file rather than trusting the edit: a project
        # declaring no <VersionPrefix> would otherwise be packed at whatever it
        # had, silently.
        written=$(declared_version "$project")
        if [ "$written" != "$version" ]; then
            echo "apply-release-plan: $csproj declares $written after being set to $version." >&2
            exit 1
        fi
        echo "$project declares $version ($level)"

        if [ "$level" = major ]; then
            suppressions=$(suppression_file "$project")
            if [ -f "$suppressions" ]; then
                rm "$suppressions"
                echo "$project: deleted $suppressions, whose break this release ships"
            fi
        fi
        ;;
    DEPENDENCY)
        # Carried by pack-planned-packages.sh, which writes the ranges file the
        # pack imports.
        ;;
    "")
        ;;
    *)
        echo "apply-release-plan: unrecognized plan line: $kind $a $b $c $d" >&2
        exit 1
        ;;
    esac
done < "$plan_file"
