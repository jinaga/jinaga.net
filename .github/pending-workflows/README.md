# Workflows this pull request could not push

The session that opened this pull request pushes with credentials that lack
GitHub's `workflow` scope, so a push carrying a file under
`.github/workflows/` is refused by the remote:

```
refusing to allow an OAuth App to create or update workflow
`.github/workflows/build-test.yml` without `workflow` scope
```

The two files beside this one are the intended contents of
`.github/workflows/build-test.yml` and `.github/workflows/release.yml`. Apply
them, and delete this directory, with:

```bash
git mv -f .github/pending-workflows/build-test.yml .github/workflows/build-test.yml
git mv -f .github/pending-workflows/release.yml .github/workflows/release.yml
git rm .github/pending-workflows/README.md
```

Until they are applied, `release.yml` still packs all six packages at their
declared versions with unbounded dependencies, and `build-test.yml` does not run
`.github/scripts/test-release-planning.sh`. Everything else in this pull request
— the planner, the scripts it calls, `Directory.Build.targets`, and the
documents — is in place.
