#!/usr/bin/env bash
# Drives the release planning scripts against fixture repositories.
#
# Each fixture is a temporary git repository holding project files, a release
# tag, and commits after it, mirroring the real dependency graph: Jinaga, the
# four projects that reference it, and Jinaga.Tool, which references nothing.
# The scripts under test are copied into the fixture's own .github/scripts, so
# every case runs the files this repository ships rather than a copy of them.
#
# Some cases read real artifacts instead of the plan: one drives
# check-declared-versions.sh against a pull request, and the packing cases pack
# a fixture and read the dependency ranges out of the .nuspec inside the
# .nupkg, which is what fails if a range never reaches the package. Those cases
# call pack-planned-packages.sh, the step both workflows pack with, so a
# workflow that packed any other way would not be the thing under test.
#
# Usage: test-release-planning.sh [case name ...]

set -euo pipefail

repo_root=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
scripts=$repo_root/.github/scripts

workdir=$(mktemp -d)
trap 'rm -rf "$workdir"' EXIT

selected=("$@")
cases_run=0
failures=0
current=""

fail() {
    echo "  FAIL $*"
    failures=$((failures + 1))
}

begin() {
    current=$1
    if [ "${#selected[@]}" -gt 0 ]; then
        case " ${selected[*]} " in
            *" $current "*) ;;
            *) return 1 ;;
        esac
    fi
    cases_run=$((cases_run + 1))
    echo "CASE $current"
    return 0
}

# ---------------------------------------------------------------- the fixtures

TAG=20260101.1

# A project file with a PackageId, a VersionPrefix, and its project references.
write_project() {
    local dir=$1 name=$2 version=$3 frameworks=$4 references=$5 extra=${6-}
    mkdir -p "$dir/$name"
    {
        echo '<Project Sdk="Microsoft.NET.Sdk">'
        echo '  <PropertyGroup>'
        if [[ $frameworks == *';'* ]]; then
            echo "    <TargetFrameworks>$frameworks</TargetFrameworks>"
        else
            echo "    <TargetFramework>$frameworks</TargetFramework>"
        fi
        echo "    <VersionPrefix>$version</VersionPrefix>"
        echo "    <PackageId>$name</PackageId>"
        echo '  </PropertyGroup>'
        if [ -n "$references" ]; then
            echo '  <ItemGroup>'
            for reference in $references; do
                echo "    <ProjectReference Include=\"..\\$reference\\$reference.csproj\" />"
            done
            echo '  </ItemGroup>'
        fi
        [ -n "$extra" ] && printf '%s\n' "$extra"
        echo '</Project>'
    } > "$dir/$name/$name.csproj"
    echo "namespace $name { public class Placeholder { } }" > "$dir/$name/Placeholder.cs"
}

# A fixture repository. `grant` chooses which spelling of the internals grant
# Jinaga uses: the assembly attribute in its own sources, or the MSBuild item.
new_fixture() {
    local name=$1 grant=${2:-attribute}
    local dir=$workdir/$name
    rm -rf "$dir"
    mkdir -p "$dir/.github/scripts"

    cp "$scripts/versioning-lib.sh" "$scripts/plan-release.sh" \
        "$scripts/apply-release-plan.sh" "$scripts/pack-planned-packages.sh" \
        "$scripts/check-declared-versions.sh" \
        "$scripts/commit-release.sh" "$scripts/read-release-plan.sh" \
        "$dir/.github/scripts/"
    cp "$repo_root/Directory.Build.targets" "$dir/Directory.Build.targets"
    printf '<Project>\n</Project>\n' > "$dir/Directory.Build.props"

    local jinaga_extra=""
    if [ "$grant" = item ]; then
        jinaga_extra=$'  <ItemGroup>\n    <InternalsVisibleTo Include="Jinaga.Test" />\n    <InternalsVisibleTo Include="Jinaga.UnitTest" />\n  </ItemGroup>'
    fi

    write_project "$dir" Jinaga 2.0.0 netstandard2.0 "" "$jinaga_extra"
    if [ "$grant" = attribute ]; then
        {
            echo '[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Jinaga.Test")]'
            echo '[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Jinaga.UnitTest")]'
        } > "$dir/Jinaga/Attributes.cs"
    fi

    write_project "$dir" Jinaga.UnitTest 2.0.0 netstandard2.0 Jinaga
    write_project "$dir" Jinaga.Notebooks 2.0.0 'net8.0;net10.0' Jinaga
    write_project "$dir" Jinaga.Maui 2.0.0 'net8.0;net10.0' Jinaga
    write_project "$dir" Jinaga.Store.SQLite 1.1.20 netstandard2.0 Jinaga
    # References nothing, and grants its internals to a project that is not
    # packable, so the planner has to drop that target.
    write_project "$dir" Jinaga.Tool 1.1.7 net8.0 "" \
        $'  <ItemGroup>\n    <InternalsVisibleTo Include="Jinaga.Tool.Test" />\n  </ItemGroup>'

    git -C "$dir" init -q -b main
    git -C "$dir" config user.email fixture@example.com
    git -C "$dir" config user.name Fixture
    git -C "$dir" add -A
    git -C "$dir" commit -q -m "The release at $TAG"
    git -C "$dir" tag "$TAG"

    printf '%s\n' "$dir"
}

# A commit after the tag that changes a project's directory.
touch_project() {
    local dir=$1 project=$2
    echo "// changed after $TAG" >> "$dir/$project/Placeholder.cs"
    git -C "$dir" add -A
    git -C "$dir" commit -q -m "Change $project"
}

suppress() {
    local dir=$1 project=$2
    cat > "$dir/$project/CompatibilitySuppressions.xml" <<'XML'
<?xml version="1.0" encoding="utf-8"?>
<Suppressions xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
  <Suppression>
    <DiagnosticId>CP0002</DiagnosticId>
    <Target>M:Placeholder.Gone</Target>
  </Suppression>
</Suppressions>
XML
    git -C "$dir" add -A
    git -C "$dir" commit -q -m "Declare the break in $project"
}

# The version the plan gives a package, so a test asserting what was packed
# compares the package with the plan rather than with a literal.
planned_version() {
    printf '%s\n' "$plan_out" \
        | sed -n "s/^PACKAGE $1 [^ ]* \([^ ]*\) .*/\1/p"
}

# Writes the plan's versions into the fixture's checkout and runs the packing
# step both workflows call, with the suffix nuget.yml would pass or with none.
# Every packing assertion goes through this, so a workflow that packed any other
# way would not be the thing under test.
pack_plan() {
    local dir=$1 out=$2 suffix=${3-} plan=$workdir/pack-plan.txt
    printf '%s\n' "$plan_out" > "$plan"
    if ! (cd "$dir" && bash .github/scripts/apply-release-plan.sh "$plan") \
            > "$workdir/apply.log" 2>&1; then
        fail "applying the plan failed: $(cat "$workdir/apply.log")"
        return 1
    fi
    rm -rf "$out"
    if ! (cd "$dir" && bash .github/scripts/pack-planned-packages.sh \
            "$plan" "$out" "$suffix") > "$workdir/pack.log" 2>&1; then
        fail "packing the plan failed: $(tail -n 20 "$workdir/pack.log")"
        return 1
    fi
}

packed_names() {
    ls -1 "$1" 2>/dev/null | tr '\n' ' '
}

expect_packed() {
    local dir=$1 project=$2 version=$3
    if [ ! -f "$dir/$project.$version.nupkg" ]; then
        fail "expected $project.$version.nupkg, found: $(packed_names "$dir")"
    fi
}

expect_not_packed() {
    local dir=$1 project=$2 found
    found=$(ls -1 "$dir" 2>/dev/null | grep -E "^$project\.[0-9]" || true)
    if [ -n "$found" ]; then
        fail "expected nothing packed for $project, found: $(printf '%s' "$found" | tr '\n' ' ')"
    fi
}

# The version range a package declares for a dependency, read out of the
# .nuspec inside the .nupkg, which is what fails if a range never reaches the
# package. Every dependency group of the package carries it, so one value here
# is both "the range arrived" and "it arrived for every framework the package
# targets".
nuspec_dependency() {
    python3 -I - "$1" "$2" <<'PY'
import re, sys, zipfile
with zipfile.ZipFile(sys.argv[1]) as archive:
    name = next(n for n in archive.namelist() if n.endswith(".nuspec"))
    text = archive.read(name).decode("utf-8-sig")
pattern = '<dependency id="%s" version="([^"]*)"' % re.escape(sys.argv[2])
print(";".join(sorted(set(re.findall(pattern, text)))))
PY
}

expect_dependency() {
    local nupkg=$1 dependency=$2 expected=$3 found
    if [ ! -f "$nupkg" ]; then
        fail "expected $(basename "$nupkg"), found: $(packed_names "$(dirname "$nupkg")")"
        return
    fi
    found=$(nuspec_dependency "$nupkg" "$dependency")
    if [ "$found" != "$expected" ]; then
        fail "$(basename "$nupkg") packs its dependency on $dependency as \"$found\", and \"$expected\" was expected"
    fi
}

# -------------------------------------------------------------- the assertions

plan_out=""
plan_err=""
plan_status=0

run_plan() {
    local dir=$1 levels=${2-}
    set +e
    plan_out=$(cd "$dir" && bash .github/scripts/plan-release.sh "$levels" 2> "$workdir/stderr")
    plan_status=$?
    set -e
    plan_err=$(cat "$workdir/stderr")
}

expect_planned() {
    if ! printf '%s\n' "$plan_out" | grep -Fxq "$1"; then
        fail "expected the plan to hold: $1"
        printf '%s\n' "$plan_out" | sed 's/^/        /'
    fi
}

expect_not_planned() {
    if printf '%s\n' "$plan_out" | grep -q "^PACKAGE $1 "; then
        fail "expected $1 to be left out of the plan"
        printf '%s\n' "$plan_out" | sed 's/^/        /'
    fi
}

expect_refusal_naming() {
    if [ "$plan_status" -eq 0 ]; then
        fail "expected a refusal, got a plan"
        return
    fi
    local text
    for text in "$@"; do
        if ! printf '%s\n' "$plan_err" | grep -qF "$text"; then
            fail "expected the refusal to name \"$text\", got: $plan_err"
        fi
    done
}

expect_plan() {
    if [ "$plan_status" -ne 0 ]; then
        fail "expected a plan, got a refusal: $plan_err"
    fi
}

# The range the plan gives one edge of the graph, so a test asserting a packed
# range compares the package with the plan rather than with a literal.
planned_range() {
    printf '%s\n' "$plan_out" \
        | sed -n "s/^DEPENDENCY $1 $2 [^ ]* //p"
}

# ------------------------------------------------------------------- the cases

if begin "a-changed-package-plans-a-patch"; then
    # The before is what release.yml does today: it packs all six packages at
    # their declared versions, whatever changed.
    fixture=$(new_fixture patch)
    touch_project "$fixture" Jinaga.Tool

    run_plan "$fixture"
    expect_plan
    expect_planned "PACKAGE Jinaga.Tool Jinaga.Tool 1.1.8 patch"
    expect_not_planned Jinaga
    expect_not_planned Jinaga.UnitTest

    run_plan "$fixture" "Jinaga.Tool=minor"
    expect_plan
    expect_planned "PACKAGE Jinaga.Tool Jinaga.Tool 1.2.0 minor"
fi

if begin "a-suppression-file-plans-a-major"; then
    fixture=$(new_fixture suppression)
    touch_project "$fixture" Jinaga.Tool
    suppress "$fixture" Jinaga.Tool

    run_plan "$fixture"
    expect_plan
    expect_planned "PACKAGE Jinaga.Tool Jinaga.Tool 2.0.0 major"

    run_plan "$fixture" "Jinaga.Tool=patch"
    expect_refusal_naming Jinaga.Tool Jinaga.Tool/CompatibilitySuppressions.xml

    run_plan "$fixture" "Jinaga.Tool=major"
    expect_plan
    expect_planned "PACKAGE Jinaga.Tool Jinaga.Tool 2.0.0 major"
fi

if begin "a-request-that-names-nothing-is-refused"; then
    fixture=$(new_fixture requests)
    touch_project "$fixture" Jinaga.Tool

    run_plan "$fixture" "Jinaga.Toolz=patch"
    expect_refusal_naming Jinaga.Toolz "not a packable project"

    run_plan "$fixture" "Jinaga.Tool=huge"
    expect_refusal_naming huge "not a level"

    run_plan "$fixture" "Jinaga.Tool"
    expect_refusal_naming Jinaga.Tool "Package=level"

    # Jinaga.Store.SQLite did not change, and no rule releases it.
    run_plan "$fixture" "Jinaga.Store.SQLite=minor"
    expect_refusal_naming Jinaga.Store.SQLite "no rule releases"
fi

if begin "a-major-of-jinaga-makes-every-dependent-major"; then
    fixture=$(new_fixture major)
    touch_project "$fixture" Jinaga

    run_plan "$fixture" "Jinaga=major"
    expect_plan
    expect_planned "PACKAGE Jinaga Jinaga 3.0.0 major"
    # The dependents have not changed, and release anyway: they have to move
    # onto Jinaga's new major to be usable with it.
    expect_planned "PACKAGE Jinaga.Notebooks Jinaga.Notebooks 3.0.0 major"
    expect_planned "DEPENDENCY Jinaga.Notebooks Jinaga Jinaga [3.0.0, 4.0.0)"
    expect_planned "PACKAGE Jinaga.Maui Jinaga.Maui 3.0.0 major"
    expect_planned "DEPENDENCY Jinaga.Maui Jinaga Jinaga [3.0.0, 4.0.0)"
    expect_planned "PACKAGE Jinaga.Store.SQLite Jinaga.Store.SQLite 2.0.0 major"
    expect_planned "DEPENDENCY Jinaga.Store.SQLite Jinaga Jinaga [3.0.0, 4.0.0)"
    # Jinaga.UnitTest sees Jinaga's internals, so its pin replaces the cap.
    expect_planned "PACKAGE Jinaga.UnitTest Jinaga.UnitTest 3.0.0 major"
    expect_planned "DEPENDENCY Jinaga.UnitTest Jinaga Jinaga [3.0.0]"
    # Jinaga.Tool references nothing and did not change.
    expect_not_planned Jinaga.Tool
fi

if begin "a-minor-of-jinaga-releases-only-changed-dependents"; then
    fixture=$(new_fixture minor)
    touch_project "$fixture" Jinaga

    run_plan "$fixture" "Jinaga=minor"
    expect_plan
    expect_planned "PACKAGE Jinaga Jinaga 2.1.0 minor"
    # The range an unchanged dependent was published with already admits
    # Jinaga's new minor, so it does not release.
    expect_not_planned Jinaga.Notebooks
    expect_not_planned Jinaga.Maui
    expect_not_planned Jinaga.Store.SQLite

    touch_project "$fixture" Jinaga.Notebooks
    run_plan "$fixture" "Jinaga=minor Jinaga.Notebooks=patch"
    expect_plan
    # A changed dependent releases at least a minor, whatever was requested.
    expect_planned "PACKAGE Jinaga.Notebooks Jinaga.Notebooks 2.1.0 minor"
    expect_planned "DEPENDENCY Jinaga.Notebooks Jinaga Jinaga [2.1.0, 3.0.0)"
fi

for grant in attribute item; do
    if begin "internals-pin-jinaga-exactly-via-$grant"; then
        fixture=$(new_fixture "internals-$grant" "$grant")
        touch_project "$fixture" Jinaga

        run_plan "$fixture"
        expect_plan
        expect_planned "PACKAGE Jinaga Jinaga 2.0.1 patch"
        # Internal types carry no versioning promise, so a patch of Jinaga can
        # break Jinaga.UnitTest, which has not changed.
        expect_planned "PACKAGE Jinaga.UnitTest Jinaga.UnitTest 2.0.1 patch"
        expect_planned "DEPENDENCY Jinaga.UnitTest Jinaga Jinaga [2.0.1]"
        expect_not_planned Jinaga.Notebooks
    fi
done

if begin "a-dependent-alone-is-capped-at-the-declared-version"; then
    fixture=$(new_fixture dependent-alone)
    touch_project "$fixture" Jinaga.Notebooks

    run_plan "$fixture"
    expect_plan
    expect_not_planned Jinaga
    expect_planned "PACKAGE Jinaga.Notebooks Jinaga.Notebooks 2.0.1 patch"
    expect_planned "DEPENDENCY Jinaga.Notebooks Jinaga Jinaga [2.0.0, 3.0.0)"
fi

if begin "a-version-already-past-the-tag-is-not-bumped-twice"; then
    fixture=$(new_fixture already-bumped)
    sed -i 's|<VersionPrefix>2.0.0</VersionPrefix>|<VersionPrefix>2.0.1</VersionPrefix>|' \
        "$fixture/Jinaga/Jinaga.csproj"
    git -C "$fixture" add -A
    git -C "$fixture" commit -q -m "A pull request that bumped Jinaga under the old rule"

    run_plan "$fixture"
    expect_plan
    # 2.0.0 at the tag, bumped at patch, rather than 2.0.1 bumped again.
    expect_planned "PACKAGE Jinaga Jinaga 2.0.1 patch"
fi

if begin "a-pull-request-may-not-write-a-version"; then
    fixture=$(new_fixture pull-request)
    git -C "$fixture" remote add origin "$fixture"
    git -C "$fixture" fetch -q origin

    run_check() {
        set +e
        check_out=$(cd "$fixture" && \
            GITHUB_EVENT_NAME=$1 GITHUB_BASE_REF=$2 \
            bash .github/scripts/check-declared-versions.sh 2>&1)
        check_status=$?
        set -e
    }

    # The before is check-declared-versions.sh refusing the opposite pull
    # request: today it fails a project changed without a bump, and passes one
    # that writes a version.
    git -C "$fixture" checkout -q -b writes-a-version
    sed -i 's|<VersionPrefix>2.0.0</VersionPrefix>|<VersionPrefix>2.0.1</VersionPrefix>|' \
        "$fixture/Jinaga/Jinaga.csproj"
    git -C "$fixture" commit -q -am "Bump Jinaga"
    run_check pull_request main
    if [ "$check_status" -eq 0 ]; then
        fail "expected a pull request writing a version to be refused"
    fi
    if ! printf '%s\n' "$check_out" | grep -qF 'Jinaga/Jinaga.csproj'; then
        fail "expected the refusal to name the project file, got: $check_out"
    fi

    git -C "$fixture" checkout -q main
    git -C "$fixture" checkout -q -b writes-no-version
    touch_project "$fixture" Jinaga
    run_check pull_request main
    if [ "$check_status" -ne 0 ]; then
        fail "expected a pull request that changes a project without a version to pass, got: $check_out"
    fi

    # A script and a document that name the property declare no version. This
    # check has to tell a version from a sentence about one, or a pull request
    # that documents the rule cannot be merged.
    git -C "$fixture" checkout -q main
    git -C "$fixture" checkout -q -b mentions-the-property
    cat > "$fixture/README.md" <<'MD'
A pull request may not change a `<VersionPrefix>`; the release writes it.
MD
    cat > "$fixture/.github/scripts/mentions.sh" <<'SH'
sed -i "s|<VersionPrefix>[^<]*</VersionPrefix>|<VersionPrefix>$version</VersionPrefix>|" "$csproj"
SH
    git -C "$fixture" add -A
    git -C "$fixture" commit -q -m "Document the rule and write a script that applies it"
    run_check pull_request main
    if [ "$check_status" -ne 0 ]; then
        fail "expected a pull request that only mentions the property to pass, got: $check_out"
    fi

    # The release commit edits every version it plans, so a push checks nothing.
    git -C "$fixture" checkout -q writes-a-version
    run_check push ""
    if [ "$check_status" -ne 0 ]; then
        fail "expected a push to check nothing, got: $check_out"
    fi
    if ! printf '%s\n' "$check_out" | grep -qF 'nothing to check'; then
        fail "expected the push to say it checked nothing, got: $check_out"
    fi
fi

if begin "the-planned-ranges-reach-the-packed-nuspec"; then
    fixture=$(new_fixture nuspec)
    touch_project "$fixture" Jinaga
    touch_project "$fixture" Jinaga.Notebooks

    run_plan "$fixture" "Jinaga=minor"
    expect_plan

    notebooks_range=$(planned_range Jinaga.Notebooks Jinaga)
    unittest_range=$(planned_range Jinaga.UnitTest Jinaga)
    if [ -z "$notebooks_range" ] || [ -z "$unittest_range" ]; then
        fail "the plan gave no range to compare the packages against"
    fi

    packed=$workdir/packed
    if pack_plan "$fixture" "$packed"; then
        expect_dependency "$packed/Jinaga.Notebooks.$(planned_version Jinaga.Notebooks).nupkg" \
            Jinaga "$notebooks_range"
        expect_dependency "$packed/Jinaga.UnitTest.$(planned_version Jinaga.UnitTest).nupkg" \
            Jinaga "$unittest_range"
        # Nothing the plan leaves alone is packed, on either feed.
        expect_not_packed "$packed" Jinaga.Tool
    fi
fi

if begin "a-preview-packs-the-planned-release"; then
    # The before is what nuget.yml did: it packed every packable project at the
    # version the project declared, with a suffix and no ranges file, so an
    # unchanged project went out as a preview of a version that had already
    # shipped, a changed one sorted below the release it followed, and each
    # dependency was an unbounded `>=`.
    fixture=$(new_fixture preview)
    touch_project "$fixture" Jinaga
    touch_project "$fixture" Jinaga.Notebooks

    run_plan "$fixture" "Jinaga=minor"
    expect_plan

    notebooks_range=$(planned_range Jinaga.Notebooks Jinaga)
    unittest_range=$(planned_range Jinaga.UnitTest Jinaga)
    if [ -z "$notebooks_range" ] || [ -z "$unittest_range" ]; then
        fail "the plan gave no range to compare the packages against"
    fi
    jinaga_preview=$(planned_version Jinaga)-ci.7

    packed=$workdir/preview-packed
    if pack_plan "$fixture" "$packed" ci.7; then
        # Only the packages in the plan, each at its planned version with the
        # suffix.
        for project in Jinaga Jinaga.Notebooks Jinaga.UnitTest; do
            expect_packed "$packed" "$project" "$(planned_version "$project")-ci.7"
        done
        for project in Jinaga.Store.SQLite Jinaga.Maui Jinaga.Tool; do
            expect_not_packed "$packed" "$project"
        done

        # A bound that names a package this run publishes carries the same
        # suffix, so the pin a package that sees internals is given resolves to
        # the preview rather than to a version that is not on the feed. The
        # upper bound of a cap is the dependency's next major, which nothing
        # publishes, so it is left as the plan gives it.
        expect_dependency "$packed/Jinaga.UnitTest.$(planned_version Jinaga.UnitTest)-ci.7.nupkg" \
            Jinaga "[$jinaga_preview]"
        expect_dependency "$packed/Jinaga.Notebooks.$(planned_version Jinaga.Notebooks)-ci.7.nupkg" \
            Jinaga "[$jinaga_preview, ${notebooks_range#*, }"
    fi

    # A bound naming a package this run does not publish stays at the released
    # version the plan gives it, because that is the version on the feed.
    fixture=$(new_fixture preview-dependent-alone)
    touch_project "$fixture" Jinaga.Notebooks

    run_plan "$fixture"
    expect_plan
    expect_not_planned Jinaga
    notebooks_range=$(planned_range Jinaga.Notebooks Jinaga)

    packed=$workdir/preview-alone-packed
    if pack_plan "$fixture" "$packed" ci.7; then
        expect_packed "$packed" Jinaga.Notebooks "$(planned_version Jinaga.Notebooks)-ci.7"
        expect_not_packed "$packed" Jinaga
        expect_dependency "$packed/Jinaga.Notebooks.$(planned_version Jinaga.Notebooks)-ci.7.nupkg" \
            Jinaga "$notebooks_range"
    fi
fi

if begin "a-preview-has-nothing-to-publish-when-nothing-changed"; then
    # Nothing changed since the latest release tag, so there is no release to
    # preview. The planner refuses, and the preview publishes nothing.
    fixture=$(new_fixture preview-nothing)

    run_plan "$fixture"
    expect_refusal_naming "nothing to release" "$TAG"
fi

if begin "a-release-can-be-published-again-from-its-tag"; then
    # The before is a release whose publish failed after its tag was pushed: the
    # planner finds nothing changed since the tag, so no run could finish it.
    fixture=$(new_fixture republish)
    touch_project "$fixture" Jinaga
    suppress "$fixture" Jinaga

    run_plan "$fixture"
    expect_plan
    cut_plan=$plan_out
    printf '%s\n' "$cut_plan" > "$workdir/cut-plan.txt"
    (cd "$fixture" && bash .github/scripts/apply-release-plan.sh "$workdir/cut-plan.txt") > /dev/null
    released=$(cd "$fixture" && bash .github/scripts/commit-release.sh "$workdir/cut-plan.txt")

    if [ -n "$(git -C "$fixture" status --porcelain)" ]; then
        fail "expected the release commit to hold every edit the plan made"
    fi
    run_plan "$fixture"
    expect_refusal_naming "nothing to release" "$released"

    # Work that lands after the tag is not part of the release.
    touch_project "$fixture" Jinaga.Tool
    if ! read_plan=$(cd "$fixture" && bash .github/scripts/read-release-plan.sh "$released" 2>&1); then
        fail "reading the plan of $released failed: $read_plan"
    elif [ "$read_plan" != "$cut_plan" ]; then
        fail "the tag carries a plan other than the one it was cut from: $read_plan"
    fi

    # The tagged commit already declares the planned versions, so it is packed
    # as it stands, with no plan applied to it.
    git -C "$fixture" checkout -q --detach "$released"
    packed=$workdir/republished
    printf '%s\n' "$read_plan" > "$workdir/read-plan.txt"
    if (cd "$fixture" && bash .github/scripts/pack-planned-packages.sh \
            "$workdir/read-plan.txt" "$packed") > "$workdir/pack.log" 2>&1; then
        expect_packed "$packed" Jinaga 3.0.0
        expect_not_packed "$packed" Jinaga.Tool
        expect_dependency "$packed/Jinaga.UnitTest.3.0.0.nupkg" Jinaga "[3.0.0]"
    else
        fail "packing $released again failed: $(tail -n 20 "$workdir/pack.log")"
    fi

    # A second release on the same day takes the next index.
    git -C "$fixture" checkout -q main
    run_plan "$fixture"
    printf '%s\n' "$plan_out" > "$workdir/next-plan.txt"
    (cd "$fixture" && bash .github/scripts/apply-release-plan.sh "$workdir/next-plan.txt") > /dev/null
    next=$(cd "$fixture" && bash .github/scripts/commit-release.sh "$workdir/next-plan.txt")
    if [ "${next%.*}" = "${released%.*}" ] && [ "${next#*.}" != 2 ]; then
        fail "expected the second release of the day to be index 2, got $next"
    fi
fi

if begin "a-tag-that-carries-no-plan-is-refused"; then
    fixture=$(new_fixture no-plan)

    # The arguments are a tag, and what the refusal has to say.
    expect_unreadable() {
        local out status
        set +e
        out=$(cd "$fixture" && bash .github/scripts/read-release-plan.sh "$1" 2>&1)
        status=$?
        set -e
        if [ "$status" -eq 0 ] || ! printf '%s\n' "$out" | grep -qF "$2"; then
            fail "expected $1 to be refused with \"$2\", got: $out"
        fi
    }
    expect_unreadable "$TAG" "carries no release plan"
    expect_unreadable 20260102.1 "there is no tag"
    expect_unreadable main "not of the form"
fi

echo
if [ "$failures" -ne 0 ]; then
    echo "Release planning tests failed: $failures in $cases_run cases."
    exit 1
fi
echo "Release planning tests passed: $cases_run cases."
