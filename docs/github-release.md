# Creating a GitHub release

These steps use PowerShell in the VS Code terminal, opened at the repository
root. Run each section in order and stop if a command fails. Node.js, npm, Git
and the authenticated GitHub CLI (`gh auth status`) must be available.

The **Windows preview package** workflow builds temporary Actions artifacts on
branch pushes. A version-tag push runs **Windows tagged release**, which builds
the installer and creates a draft GitHub Release. Neither publishes a release
without your review.

## 1. Check the branch

```powershell
git switch main
git pull --ff-only origin main
git status --short --branch
```

Resolve any pull error and review any existing changes before continuing.

## 2. Choose a new version

Choose a version that has not already been tagged. In the example below,
replace `0.1.0-preview.5` with your chosen version. Keep the same terminal open
so that the variables remain available for later commands.

```powershell
$version = '0.1.0-preview.5'
$tag = "v$version"
git tag --list $tag
git ls-remote --tags origin "refs/tags/$tag"
```

Both tag commands should print nothing. If either prints a tag, choose a
different version; do not replace an existing tag. If the remote check fails,
resolve the error before continuing.

## 3. Update the version and release notes

Capture the current version before changing it, then update the package and
lockfile without creating a Git tag:

```powershell
$previousVersion = (Get-Content package.json -Raw | ConvertFrom-Json).version
npm version $version --no-git-tag-version --ignore-scripts
```

Copy the previous release notes as a starting point. The destination must not
already exist:

```powershell
$previousNotes = "docs\releases\$previousVersion.md"
$notes = "docs\releases\$version.md"
if (-not (Test-Path -LiteralPath $previousNotes)) { throw "Missing $previousNotes" }
if (Test-Path -LiteralPath $notes) { throw "$notes already exists; review it instead" }
Copy-Item -LiteralPath $previousNotes -Destination $notes
code $notes
```

Change the heading to the new version and review the whole file, including its
features, limitations and security advice. Save it before continuing. Update
other version-specific documentation as appropriate. The tag must match the
version in `package.json`, and the notes filename must match that version.

## 4. Check and commit

```powershell
npm run format:check
git status --short
git diff
```

If formatting fails, format the reported files and rerun the check. For
example, if it reports the three Grid schema files:

```powershell
npm exec -- prettier --write docs\gridset-change-schemas\aacpipe-clear-cells.cellschema.json docs\gridset-change-schemas\aacpipe-sentence-cells.cellschema.json docs\gridset-change-schemas\aacpipe-speak-commands.cellschema.json
npm run format:check
```

Stage the version and notes, **and explicitly stage every code fix** intended
for this release. The commands below stage only the version, notes and the
example Grid schemas; they do not automatically include other fixes. For
example, if the smoke-test script was fixed, also run
`git add scripts\smoke-package.mjs`:

```powershell
git add package.json package-lock.json $notes
git add docs\gridset-change-schemas\aacpipe-clear-cells.cellschema.json docs\gridset-change-schemas\aacpipe-sentence-cells.cellschema.json docs\gridset-change-schemas\aacpipe-speak-commands.cellschema.json
git diff --cached --stat
git diff --cached
git status --short
```

Make sure all intended release changes are staged and no unrelated changes
are staged. Then commit and push:

```powershell
git commit -m "Prepare $version release"
git push origin main
```

Do not continue if either command fails or if intended release changes remain
uncommitted: the tag uses the committed files, not the working tree.

## 5. Verify the branch build

Before creating a tag, check that the preview run for the commit just pushed
to `main` succeeds:

```powershell
git rev-parse HEAD
gh run list --workflow preview.yml --limit 10
```

Find the run for `main` and the same commit, copy its run ID, and replace
`RUN_ID` below:

```powershell
gh run watch RUN_ID
```

If it fails, fix the problem, commit and push the fix, and verify the new
branch run. Do not tag an unverified commit. The tagged release workflow also
runs its own checks, so a successful preview does not guarantee its success.

## 6. Push the tag

Recheck that the tag is still unused locally and remotely:

```powershell
git tag --list $tag
git ls-remote --tags origin "refs/tags/$tag"
```

If both commands succeed and print nothing, create and push the tag:

```powershell
git tag -a $tag -m "AACpipe $version"
git push origin $tag
```

Pushing the tag starts the release workflow. An existing tag points to its
original commit: rerunning its workflow will not include later fixes. Commit
fixes and use a new version and tag instead.

## 7. Review the build and draft release

Find the run for your tag:

```powershell
gh run list --workflow release.yml --limit 10
```

Copy its run ID and replace `RUN_ID` below:

```powershell
gh run watch RUN_ID
```

If the run fails, inspect the failed step in GitHub Actions; a draft is not
guaranteed to exist. On success, find the draft under GitHub **Releases**. It
contains the installer, checksum, licence and third-party notices. Review the
draft and complete the [release checklist](release-checklist.md) before
clicking **Publish release**. Versions with a prerelease suffix are marked as
prereleases automatically.
