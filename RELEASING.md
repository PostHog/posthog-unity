# Releasing

This document describes how to release a new version of the PostHog Unity SDK.

## Overview

Releases use [changesets](https://github.com/changesets/changesets) for version management and changelog generation:

1. Add a changeset to your PR describing the change
2. Merge the PR — GitHub Actions handles the rest (no release label required)

## Prerequisites

- [Node.js](https://nodejs.org/) (see `.nvmrc` for version)
- [pnpm](https://pnpm.io/) installed (`npm install -g pnpm`)

Run `pnpm install` to install dependencies.

## Adding a Changeset

When you make a change that should be included in the next release, add a changeset:

```bash
pnpm changeset
```

This will prompt you to:

1. Select the package(s) affected (`com.posthog.unity`)
2. Choose the semver bump type (patch/minor/major)
3. Write a summary of the change

The changeset file is created in `.changeset/` and should be committed with your PR.

### Version Guidelines

Follow [Semantic Versioning](https://semver.org/):

- **patch**: Bug fixes, backwards compatible
- **minor**: New features, backwards compatible
- **major**: Breaking changes

## Release Process

### 1. Create your PR with a changeset

Include a changeset file in your PR (created via `pnpm changeset`).

### 2. Merge the PR

No release label is required. When the PR is merged to `main`, the release workflow:

1. Checks that the version on `main` was released, and checks for pending changesets
2. Applies the pending version in a job without release credentials and builds the package
3. Sends a Slack notification requesting approval
4. On approval:
   - Applies changesets (bumps version, updates CHANGELOG.md)
   - Syncs version to `com.posthog.unity/package.json` and `SdkInfo.Generated.cs`
   - Commits the version bump to `main`
   - Creates a git tag (`vX.Y.Z`)
   - Creates a GitHub Release, tagged `X.Y.Z`, with the notes from CHANGELOG.md

### Manual trigger

You can also trigger the release workflow manually from the [Actions tab](../../actions/workflows/release.yml) via **Run workflow**.

## Version Pinning for Users

Users can install specific versions via git URL:

```text
# Latest
https://github.com/PostHog/posthog-unity.git?path=com.posthog.unity

# Specific version
https://github.com/PostHog/posthog-unity.git?path=com.posthog.unity#v0.1.0
```

## Troubleshooting

### Release workflow didn't trigger

The workflow only triggers when:

- A PR with a changeset is merged to `main`
- Or manually via workflow_dispatch

### "No changesets found" error

Ensure your PR includes a changeset file in `.changeset/`. Run `pnpm changeset` to create one.

### Unfinished releases

The version bump is committed to `main` before the release is tagged, so a failure in between leaves a version on `main` that never shipped. A version is unfinished if its `X.Y.Z` tag is missing. The GitHub Release creates that tag, after the workflow pushes `vX.Y.Z`. While a version is unfinished, every `Release` run fails in `Check for changesets`, even with no pending changesets, so the next release can't bump past it.

1. On the run that failed, use **Re-run failed jobs** and approve the `Release` environment again. The rerun finds the version bump that is already on `main`, skips the commit, and creates whatever is missing at that commit: the `vX.Y.Z` tag and the GitHub Release. Changesets merged since then wait for the next run.
2. Re-run the blocked `Release` run, if there is one.

Don't use **Re-run all jobs**. It starts again from `Check for changesets`, which then fails because the version is unfinished, and after that the run can't finish the release.

A re-run isn't possible when someone already used **Re-run all jobs**, when the run is more than 30 days old, or when the bug is in `release.yml` itself, because a re-run uses the workflow file from the original run. In that case, create the missing `vX.Y.Z` tag and the `X.Y.Z` GitHub Release by hand at the `chore: release X.Y.Z` commit, not at the tip of `main`. The release tags are protected, so use a one-off workflow, reviewed by a maintainer, that runs under the `Release` environment with the Releaser App's token.

If the version can't or shouldn't be released, abandon it. Merge a changeset if none is pending, then run `Release` from the Actions tab with `allow_untagged` checked. The next version is released instead, and its GitHub release notes include the abandoned version's changelog entry. Don't abandon a version whose `vX.Y.Z` tag exists: users can already install it, so create the missing GitHub Release instead.

### Failed or cancelled release

The independent [release failure notification workflow](.github/workflows/release-failure-notification.yml) checks every completed main-branch release attempt and alerts if a job failed, timed out, or was cancelled. It also alerts when the run failed but the version bump, commit, and tag job never ran, which happens when GitHub Actions stops mid-run. Once the GitHub release exists, alerts describe follow-up problems rather than claiming the release failed. The workflow still alerts if the GitHub release exists but the released Slack notification was skipped. It only acts on runs that a push or a manual dispatch started in this repository.

Cancelled runs with no jobs are ignored, including superseded queued runs and manual cancellations before any job is created. A version-bump failure before any steps ran is also ignored when the rejection-reply step confirms an explicit rejection in the same attempt and no other job failed.

Job inspection retries transient GitHub API failures up to three times. If inspection still fails, it logs the HTTP status or error type and message, then posts a fallback alert with the overall run status and logs link so the release can be checked manually. Error diagnostics stay in the run log, not in the Slack message.

Alerts reply to the approval thread in the release approvals Slack channel. The release workflow preserves the thread timestamp in a run artifact for 30 days, independently of release approval. Failed-job reruns reuse the latest available thread from the same or an earlier attempt. If the timestamp is missing, invalid, or unavailable, the alert falls back to a new channel message. The completion workflow must be present on the default branch to run.
