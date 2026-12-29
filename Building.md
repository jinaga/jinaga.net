# Building Jinaga.NET

To build Jinaga.NET locally, either use Visual Studio, or the command line.
Using the command line, execute the following commands from the root folder:

```bash
dotnet restore
dotnet build
dotnet test
```

## Versioning

Each packable project declares its own version as a `<VersionPrefix>` in its
`.csproj`: `Jinaga`, `Jinaga.UnitTest`, `Jinaga.Notebooks`,
`Jinaga.Store.SQLite`, `Jinaga.Maui` and `Jinaga.Tool`. That is the only place a
version is written. Nothing derives a version from git history, so a shallow
clone builds.

A version is one decision, taken when a release is cut, and `release.yml` takes
it. **A pull request never writes a version.**
`.github/scripts/check-declared-versions.sh` refuses a pull request whose diff,
against its merge base, changes a `<VersionPrefix>` line. It compares with the
merge base and not with the latest release tag, because `main` carries the
versions the last release wrote, and the release commit pushed to `main` edits
every version it plans.

It is a `<VersionPrefix>` and not a `<Version>` so that a suffix can be appended
on the command line. `nuget.yml` publishes to GitHub Packages a preview of the
release `release.yml` would cut from the same commit: it runs the same planner,
writes the planned versions in the runner's checkout alone, and packs the
planned packages with `--version-suffix ci.<run number>`. Each one is therefore
a prerelease such as `2.0.1-ci.812`, which cannot take the plain version
`release.yml` later publishes to nuget.org, and which sorts above the release it
follows rather than below it. Nothing is committed, tagged or released.

It takes the same optional `levels` input as `release.yml`, with the same
meaning, so a preview of a minor can be published. Every refusal is the
planner's, including the one for a commit that changed nothing since the latest
release tag: the run fails with that message and publishes nothing. Nothing in
`nuget.yml` names a package. `release.yml` passes no suffix.

`.github/scripts/validate-package-apis.sh` packs each library against a
baseline, so a public API removed or changed since the last shipped version
fails the build. The baseline is derived each time, never declared: it is the
`<VersionPrefix>` the project declared at the latest release tag, or, until the
first release under this scheme, the highest stable version of the package on
nuget.org. A pull request it refuses does one of two things:

- restores the API;
- commits a `CompatibilitySuppressions.xml` beside the project, generated with
  `dotnet pack <project> -c Release -p:ApiCompatGenerateSuppressionFile=true`
  (with `PACKAGE_VALIDATION_BASELINE_PROJECT` and
  `PACKAGE_VALIDATION_BASELINE_VERSION` set, as the script sets them), and says
  in its description why the break is intended.

That suppression file is how a pull request declares an intended break. The
release reads it as the signal to bump the project's major, and deletes it in
the release that ships it.

Both scripts read history a shallow clone lacks: `check-declared-versions.sh`
reads the merge base, and `validate-package-apis.sh` the `YYYYMMDD.N` release
tags. So `build-test.yml` runs them and nothing runs them before a push.

## Releasing to NuGet

A release is cut by dispatching the `Release` workflow, `.github/workflows/release.yml`.
It takes three inputs:

- **`levels`** — an optional string of `Package=level` pairs, such as
  `Jinaga=minor Jinaga.Tool=major`. A changed package defaults to **patch**, so
  a patch release of everything that changed needs no input at all. A name that
  is not a packable project, a level that is not `patch`, `minor` or `major`,
  and a level asked for a package that nothing releases are each refused by
  name.
- **`republish`** — the tag of a release whose publish failed. See
  [When a publish fails](#when-a-publish-fails).
- **`dry-run`** — checked by default. A dry run prints the plan and stops,
  having written, tagged and published nothing. Uncheck it to cut the release.

`.github/scripts/plan-release.sh` builds the plan, and
`.github/scripts/test-release-planning.sh` drives it against fixture
repositories on every pull request. Given the repository at `HEAD`, the latest
release tag and the levels asked for, the planner prints each package that
releases, the version it releases at, and the range each of its dependencies is
packed with. The rules:

- A package releases when it is packable and its directory changed since the
  latest release tag. Its version is the version it declared **at that tag**,
  bumped at its level, so a project whose declared version already moved past
  the tag is not bumped a second time.
- A changed package defaults to **patch**, and releases at **major** when a
  `CompatibilitySuppressions.xml` sits beside it. A lower level asked for such a
  package is refused, naming the file.
- Every release of a package is packed with each of its dependencies capped
  below that dependency's next major, as in `[2.1.0, 3.0.0)`. A published
  package then never admits a major of its dependency that it was not built
  against.
- When a dependency releases a **major**, every package that references it
  releases a major, changed or not: it has to move onto the new major to be
  usable with it, and that move forces the major onto its own consumers.
- When a dependency releases a **minor**, a changed package that references it
  releases at least a minor. An unchanged one does not release, because the
  range it was published with already admits the new minor.
- A package that a dependency grants its internals to releases with **every**
  release of that dependency, a patch included, and pins it exactly, as in
  `[2.0.2]`, in place of the cap. Internal types carry no versioning promise, so
  any release can break it. Today that is `Jinaga.UnitTest` alone.
- The levels a package is given by more than one rule combine to the highest.

The packages that reference another are read from the `ProjectReference` items,
and the packages that may see its internals from its `InternalsVisibleTo`
declarations, in either spelling: the assembly attribute in its sources, and the
MSBuild item in its project file. Neither set is listed anywhere.

Every refusal happens in the planner, which writes nothing, so a release that
would publish an incompatible set stops before a version is written, a tag is
cut or a package is pushed.

Having planned, the workflow writes each new `<VersionPrefix>`, deletes the
suppression file of each package releasing at major, commits, and tags the
commit `YYYYMMDD.N`: the date it runs, with `N` one higher than the highest
index already on that date. It packs only the packages in the plan and logs in to
nuget.org, and only then pushes the commit and the tag, together, to the branch
it was dispatched on. Then it publishes the packages and creates a GitHub release
for the tag with generated notes.

The workflow is the only thing that creates a `YYYYMMDD.N` tag. The planner reads
what changed since the latest one, so a tag made by hand publishes nothing and
hides every change before it from the next release.

The dependency ranges reach each package through
`.github/scripts/pack-planned-packages.sh`, the one step both feeds pack with:
it generates an MSBuild file that `Directory.Build.targets` imports when
`dotnet pack` is given its path as `JinagaPackRangesFile`. Nothing is committed,
and the range is visible in the `.nuspec` inside the `.nupkg` rather than in any
project file. A preview's bound on a package the same run publishes carries that
run's suffix, so the preview depends on previews; a bound on a package the plan
leaves alone stays at the released version the plan gives it.

### When a publish fails

A run that fails before its push step leaves nothing behind. Fix the cause and
dispatch the release again.

A run that fails after it has pushed the tag cannot be planned again, because
nothing has changed since that tag. Dispatch the workflow with `republish` set to
the tag instead:

```bash
gh workflow run release.yml --ref main -f republish=20261217.1 -f dry-run=false
```

The tag's message carries the plan it was cut from. The workflow checks out the
tag, packs that plan, publishes the packages that nuget.org does not have yet,
and creates the GitHub release if it is missing. A tag that carries no plan is
refused by `.github/scripts/read-release-plan.sh`, which covers every release cut
before the tag carried one.

### Release Servicing Branches

When preparing a new major or minor release, create a release servicing branch
named `vx.y`.

To produce a new service release, merge your fixes into the servicing branch and
dispatch `release.yml` on that branch. `latest_release_tag` reads only the tags
reachable from the branch it runs on, so the plan is built against that line's
own last release, and the release commit and its tag land on the servicing
branch.
