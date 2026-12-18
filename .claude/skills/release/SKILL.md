---
name: release
description: Create a new JIM release — updates VERSION, CHANGELOG, PowerShell manifest, commits, tags, and pushes
argument-hint: "[version] (optional — e.g., 0.4.0 or 0.4.0-alpha; if omitted, you'll choose after reviewing the changelog)"
---

# Create a JIM Release

Follow the release process defined in `engineering/RELEASE_PROCESS.md` to create a new release of JIM.

> **Releases are tag-driven.** The `release.yml` workflow runs on tag push, not on commits to `main`. The published artefacts are built from the commit the tag points at. The `main` branch is protected and rejects direct pushes — the release commit must land on `main` via a PR. The cleanest sequence is: PR first, merge, then tag the merge commit on `main` and push the tag.

If a version was provided via `$ARGUMENTS`, note it but do NOT act on it yet — the version will be confirmed after changelog validation.

## Pre-Flight Checks

Before starting, verify:

1. **You are on the `main` branch** and it is clean (no uncommitted changes):
   ```
   git status
   git branch --show-current
   ```

2. **Main is up to date with remote**:
   ```
   git fetch origin main
   git log --oneline origin/main..main
   ```
   If behind, pull first. If ahead or diverged, stop and alert the user.

3. **All tests pass** — run the full solution build and test:
   ```
   dotnet build JIM.sln
   dotnet test JIM.sln
   ```
   If any test fails, stop and report. Do NOT proceed with a failing build.

4. **The `[Unreleased]` section of `CHANGELOG.md` has entries**. If it is empty, warn the user — a release with no changelog entries is unusual.

5. **Review pinned Docker dependencies**: Check for open Dependabot base-image digest PRs and open `apt-pin-check` PRs, and flag them so the user can merge them before tagging. No manual verification of apt versions is needed: the production stages run `apt-get upgrade` before the pinned installs (a stale pin fails the build), and the `scan-images` CI job builds and scans every production image on each push to `main`.

6. **Check the Active Directory lab gate.** First check whether it is enforced: `gh variable get JIM_AD_LAB_GATE_ENFORCED`. Unless that prints `true`, the gate is not enforced yet (the lab has not had its first green run), so skip this check and the gate in Step 8, and tell the user the release will carry a "gate not enforced" warning. While it is `true`, `release.yml` refuses to run for a commit whose `jim-ad-lab` commit status is not `success`, and there is no override, so find out now rather than at the tag push:
   ```
   pwsh -File ./scripts/Test-ReleaseGate.ps1 -Context jim-ad-lab -Sha "$(git rev-parse origin/main)"
   ```
   The status is posted on the exact SHA that `.github/workflows/ad-lab.yml` tested (the nightly run of `main`, or a dispatched run), so this is an early warning about the tip of `main` and nothing more: **the release commit, the merge commit of the release PR, does not exist yet and has no status of its own.** It needs its own dispatched `ad-lab.yml` run before it is tagged (Step 8), which takes hours at the Medium template; that is the expected cost of the gate, not a fault in it.
   - **Exit 0:** carry on. Step 8 still applies to the release commit.
   - **Exit 1 (`failure`, `error`, `pending` or not reported):** stop and tell the user what the script printed (the state, the run link, the remedy). A red night is a real result against a real Windows Server domain controller; the way forward is a fix and a dispatched re-run, never a way round the gate. If the tip of `main` simply has no status yet, dispatch one now (`./scripts/Start-AdLabRun.ps1`, which waits for the lab to be free rather than cancelling a run waiting for it) so the answer is ready sooner.
   - **Its AD FS gate.** The same run posts `jim-ad-lab-adfs` for its AD FS sign-in checks. Check `gh variable get JIM_AD_LAB_ADFS_GATE_ENFORCED`; unless it prints `true`, skip this and its part of Step 8 and tell the user the release will carry a "gate not enforced" warning. While it is `true`, also run `pwsh -File ./scripts/Test-ReleaseGate.ps1 -Context jim-ad-lab-adfs -Sha "$(git rev-parse origin/main)"`, and treat its exit codes the same way.
   - **Its Entra ID gate.** The same run posts `jim-sso-entra` for its Entra ID sign-in checks (Scenario 035, against the JIM test tenant). Check `gh variable get JIM_SSO_ENTRA_GATE_ENFORCED`; unless it prints `true`, skip this and its part of Step 8 and tell the user the release will carry a "gate not enforced" warning. While it is `true`, also run `pwsh -File ./scripts/Test-ReleaseGate.ps1 -Context jim-sso-entra -Sha "$(git rev-parse origin/main)"`, and treat its exit codes the same way; a red result can be an Entra ID or tenant outage, which the run's log names.

7. **Check the pre-release integration gate.** First check whether it is enforced: `gh variable get JIM_PRE_RELEASE_GATE_ENFORCED`. Unless that prints `true`, skip this check and that gate in Step 8, and tell the user the release will carry a "gate not enforced" warning. While it is `true`, `release.yml` refuses to run for a commit whose `jim-pre-release` commit status (posted by `.github/workflows/pre-release.yml`, the full integration suite against Samba AD, OpenLDAP and 389 Directory Server) is not `success`, with no override. The release commit does not exist yet, and merging the release PR (it changes `VERSION`) starts the suite on it by itself, so there is nothing to check yet beyond whether the suite is healthy: look at the most recent run (`gh run list --workflow pre-release.yml --limit 3`) and tell the user if it failed, because the same failure would hold the release up for about two hours after the merge.

8. **Check the deployment lab gate.** First check whether it is enforced: `gh variable get JIM_DEPLOY_LAB_GATE_ENFORCED`. Unless that prints `true`, skip this check and that gate in Step 8, and tell the user the release will carry a "gate not enforced" warning. While it is `true`, `release.yml` refuses to run for a commit whose `jim-deploy-lab` commit status (posted by `.github/workflows/deploy-lab.yml`, which installs and upgrades a bundle of the commit on fresh air-gapped VMs) is not `success`, with no override. It runs nightly on `main`, so check the tip of `main` now as an early warning: `pwsh -File ./scripts/Test-ReleaseGate.ps1 -Context jim-deploy-lab -Sha "$(git rev-parse origin/main)"`. On exit 1, tell the user what it printed; a red night is a real installation or upgrade failure, and the way forward is a fix. Merging the release PR starts the lab on the release commit by itself.

## Documentation Review and Update

Before validating the changelog, ensure all documentation reflects the current state of the codebase.

### 1. Identify what changed since the last release

Get the last release tag and list all commits since then:
```
git describe --tags --abbrev=0
git log <last-tag>..HEAD --oneline --no-merges
```

From this list, identify commits that introduced:
- New features or capabilities
- Changed behaviour or configuration
- New or modified API endpoints
- New connectors, components, or services
- Architectural changes (new projects, containers, dependencies)
- Changed deployment or setup steps

### 2. Review and update documentation

Cross-reference the identified changes against the documentation and update any that are out of date.

**Customer-facing site (`docs/`, MkDocs)**:
- **`README.md`** (root) — Feature list, quick-start instructions, architecture overview, prerequisites
- **`docs/index.md`** — MkDocs landing page (feature cards, capabilities)
- **`docs/getting-started/`** — Deployment and first-run guidance
- **`docs/concepts/`** — Architecture, sync pipeline, Synchronisation Rules, JML lifecycle
- **`docs/administration/`** — Configuration env vars, SSO setup, troubleshooting
- **`docs/connectors/`** — LDAP, File, etc.
- **`docs/powershell/`** — Cmdlet reference pages
- **`engineering/developer/`** — Architecture, building, testing, contributing
- **`docs/api/`** — REST endpoint docs
- **`docs/reference/`** — Roadmap, glossary
- **Any other `.md` files in `docs/`** that are affected by the changes

**Internal engineering docs (`engineering/`, not part of MkDocs site)**:
- **`engineering/DEVELOPER_GUIDE.md`** — Comprehensive development guide
- **`engineering/DATABASE_GUIDE.md`** — Schema, migrations, connection pooling, backup/restore
- **`engineering/TESTING_STRATEGY.md`** / **`engineering/INTEGRATION_TESTING.md`** — Testing approach
- **`engineering/COMPLIANCE_MAPPING.md`** — Security framework mapping
- **`engineering/CACHING_STRATEGY.md`** — Caching architecture
- **`engineering/CANCELLATION_SAFETY.md`** — Cancellation invariants
- **`engineering/OPTIMISATIONS.md`** — Performance notes
- **`engineering/RELEASE_PROCESS.md`** — Release steps (if the process itself has changed)
- **`engineering/JIM_AI_ASSISTANT_CONTEXT.md`** / **`engineering/JIM_AI_ASSISTANT_INSTRUCTIONS.md`** — AI assistant docs (bump their `Document Version` field if content changes)

For each file, check whether the changes since the last release have made any content inaccurate, incomplete, or missing. Make the updates directly — do not just flag them.

### 3. Review and update architectural diagrams

#### C4 Architecture Diagrams (hand-authored inline SVGs)

The C4 views (System Context, Containers, and the component views) are **hand-authored inline SVGs** under `docs/assets/diagrams/`, with self-contained light/dark README copies under `.github/diagrams/`. There is no DSL and no diagram generator; edits are made by hand following `docs/CLAUDE.md` (Concept Diagrams) and `engineering/DESIGN.md` > Diagrams.

1. **Review the SVGs under `docs/assets/diagrams/`** against the current codebase. Check that:
   - All containers (services, databases) are represented
   - All components within each container are current
   - Relationships between components/containers are accurate
   - Any new connectors, services, or significant components added since the last release are included
   - Removed or renamed components are cleaned up
   - Hard-coded numbers in container/component descriptions (e.g. "Cross-platform module with N cmdlets") still match reality; verify against `src/JIM.PowerShell/JIM.psd1` `FunctionsToExport`

2. **Edit the SVGs by hand** if any changes are needed, keeping all colours as `--jimdg-*` classes (never colour literals) per the Concept Diagrams conventions in `docs/assets/stylesheets/custom.css`.

3. **Regenerate the README copies** if `system-context.svg` or `containers.svg` (or the `--jimdg-*` tokens in `custom.css`) changed:
   ```
   pwsh ./scripts/Export-ReadmeDiagrams.ps1
   ```
   This writes self-contained light/dark SVGs to `.github/diagrams/`. Commit the results.

#### Mermaid Process Diagrams

Review each Mermaid diagram in `engineering/developer/diagrams/` against the current codebase behaviour:

- `FULL_IMPORT_FLOW.md` — Object import, duplicate detection, deletion detection
- `FULL_SYNC_CSO_PROCESSING.md` — Per-CSO sync decision tree
- `DELTA_SYNC_FLOW.md` — Delta sync watermark and early exit logic
- `EXPORT_EXECUTION_FLOW.md` — Export batching, parallelism, retry
- `PENDING_EXPORT_LIFECYCLE.md` — Pending Export state machine
- `WORKER_TASK_LIFECYCLE.md` — Worker polling, dispatch, heartbeat
- `SCHEDULE_EXECUTION_LIFECYCLE.md` — Schedule step groups and recovery
- `CONNECTOR_LIFECYCLE.md` — Connector interface and lifecycle
- `ACTIVITY_AND_RPEI_FLOW.md` — Activity and RPEI accumulation
- `MVO_DELETION_AND_GRACE_PERIOD.md` — Deletion rules and grace periods

Each diagram has a `> Last updated: <date>, JIM v<version>` line near the top. If the logic still matches, no edit is needed. If you do edit a diagram, update that line to today's date and the version being released.

#### Diagram references in documentation

Verify that pages embedding or linking to diagrams are up to date:
- `README.md` — SVG references in the Architecture section (light/dark variants under `.github/diagrams/`)
- `docs/concepts/architecture.md` and other docs/ pages that embed C4 diagrams
- `engineering/DEVELOPER_GUIDE.md` — C4 and Mermaid diagram listings and links

If new diagrams were added or existing ones renamed/removed, update these references accordingly.

### 4. Generate junctional.io site update prompt

Fetch the public marketing site at `https://junctional.io/` and compare its content against the current state of JIM. Areas to inspect:

1. **Feature claims** — Are listed features still accurate? Are significant new features missing?
2. **Architecture descriptions** — Does the site's description of JIM's architecture match the current state?
3. **Connector/integration list** — Are all supported connectors and integrations represented?
4. **Deployment/requirements** — Are prerequisites and deployment descriptions current?
5. **Visuals other than the product tour's screenshots** — Are diagrams and illustrations representative of the current product? (The tour's screenshots are refreshed by the `jim-screenshots` job; see Step 9.)

> Note: the legacy `tetron.io/jim` page has been retired; do NOT fetch or reference it.

This skill **does not edit the marketing site directly, and does not present marketing recommendations inline in chat**. The junctional.io site has its own dedicated agent which is authoritative on the site's structure, tone, and conventions, and will know more about the site than you do. Your job here is to **prime that agent with content-change suggestions**, not to dictate changes or critique the site's structure.

Produce a markdown prompt document at `/tmp/junctional-site-prompt-v<version>.md` (outside the JIM repo — do NOT add it to git, do NOT place it under the workspace). The user will copy this file out and hand it to the junctional.io site agent in a separate session.

The prompt should:
- Open with context: this is an advisory list of content suggestions arising from the JIM v<version> release; the site agent is authoritative and should treat each item as a suggestion to evaluate, refine, or reject as it sees fit
- Be written in second person addressed to the site agent ("you may want to consider …"), not as instructions to a human
- Group suggestions by area (features, connectors, architecture, deployment, visuals, removals) so the site agent can prioritise
- For each suggestion, include: **what area it relates to**, **what changed in JIM** (with a brief technical reason or pointer to the changelog entry), **what the site currently says or shows** (if you observed it during the fetch), and **a suggestion for what could be added/changed/removed** — phrased as "consider …", "you may want to …", or "this might be worth refreshing because …", never as "change X to Y"
- Highlight any deprecations or removals that the site might still be advertising
- Close with a note that the product tour's screenshots are out of scope of this prompt: JIM's `jim-screenshots` job opens their pull request on junctional.io (branch `screenshots/v<version>`) once the pre-release suite passes, and it merges itself when the release is published, so the site agent should leave the images and `imageVersion` to it, though it may suggest alt text changes where a step's image has visibly changed

After writing the file, tell the user the absolute path to the prompt and remind them it is intentionally outside the repo and should be handed to the junctional.io site agent. Do NOT stage or commit the file.

### 5. Present documentation changes for review

Show the user a summary of all documentation and diagram changes made:
- List of files updated and what changed in each
- Any new diagrams added
- The path to the junctional.io site prompt file (e.g. `/tmp/junctional-site-prompt-v<version>.md`), noted as out-of-repo content for the user to hand to the junctional.io site agent
- Ask the user to confirm before proceeding to changelog validation

Once confirmed, commit the documentation updates on a release branch (do NOT commit to `main` directly — branch protection blocks that). If you are not already on a release branch, create one first:
```bash
git checkout -b release/v<version>
git add README.md docs/ engineering/ .github/diagrams/
git commit -m "docs: update documentation and diagrams for v<version> release"
```

## Changelog Validation

Before proceeding with version updates, validate AND prune the `[Unreleased]` section. Entries are written at PR time by whoever made the change, optimised for "did I capture my change" rather than "would a customer care", so the section accumulates test-only, internal, and over-long entries. **The default failure mode of this step is letting those through.** It is therefore removal- and tightening-biased, not just gap-finding. Do NOT characterise the section as "fine" or "well-maintained" without running every entry through the checks below.

1. **Run the mechanical lint first** (zero false positives; catches off-list emojis):
   ```
   pwsh -File ./scripts/Lint-Changelog.ps1 -WarningsAsErrors
   ```
   Every **ERROR** must be resolved before release: an entry leading with an off-list emoji (e.g. a test tube or lipstick) is almost always a non-customer-facing entry that should be **removed**, not re-emojied. Treat every **WARNING** (too long; references a test scenario/integration test; exposes EF Core internals; names an internal `*Async` method; describes a refactor) as a removal-or-rewrite candidate to resolve, not noise to skip.

2. **Get the last release tag and list commits since it**:
   ```
   git describe --tags --abbrev=0
   git log <last-tag>..HEAD --oneline --no-merges
   ```

3. **Audit EVERY existing `[Unreleased]` entry for removal (mandatory pass).** For each entry, classify keep/remove against the "When NOT to add an entry" rules in `engineering/CLAUDE.md`. **Remove** (do not keep "just in case") anything that is:
   - test-only — integration/unit test scenarios or helpers (a `🧪`-style entry should essentially never ship to customers);
   - dev tooling, CI/CD, or build infrastructure;
   - internal refactoring with no user-facing impact (e.g. an entry whose substance is "now routes through the lightweight `SomethingAsync` variant");
   - a trivial UI or internal tweak a customer would not notice or care about.
   Present the proposed removals to the user with a one-line reason each, and confirm before deleting.

4. **Find missing entries.** Cross-reference the commit list against what remains: list any user-facing change (feature, fix, performance, behaviour change, removal) with no corresponding entry, propose wording, and confirm before adding. Correctly-excluded commits (docs, CI, tests, refactoring) need no entry.

5. **Tighten every kept entry (default, not optional).** Rewrite each remaining entry to one sentence, two at most: benefit-led, dropping internal class/method/file names, "previously X / now Y" chains, and step-by-step fix narration (full criteria in `engineering/CLAUDE.md`). Lead with a canonical emoji (✨ new, 🐛 fix, ⚡ performance, 🔄 changed, 🗑️ removed, 🔒 security, 📦 deployment, 🖥️ UI/UX). Present the rewrites. Accuracy is not the bar here, customer-readability is — do not leave an over-long entry because it is "correct".

6. **Apply the confirmed removals, additions, and rewrites to `[Unreleased]`, then re-run the lint clean** (`pwsh -File ./scripts/Lint-Changelog.ps1 -WarningsAsErrors` exits 0) before proceeding.

## Version Confirmation

Now that the changelog is complete and validated, the user can make an informed versioning decision.

1. Read the current `VERSION` file to show the current version
2. Present the **final `[Unreleased]` section** of `CHANGELOG.md` to the user — this is what will become the release notes
3. If a version was provided via `$ARGUMENTS`, propose it. Otherwise, suggest a version based on the scope of changes (patch for fixes only, minor for new features, major for breaking changes)
4. **Ask the user to confirm or choose the version** before proceeding

Do NOT proceed until the user has confirmed the version number.

## Re-validate the Priority Pages

Each priority docs page records the release it was last checked against, as `validated: vX.Y.Z` in its front matter (PRI-1 in `engineering/DOCUMENTATION_STANDARD.md`). They are the pages that decide whether JIM is adopted, installed and trusted, so none ships unchecked. List the ones due for this release:

```
pwsh ./scripts/Get-DocsDueForValidation.ps1 -Version <version>
```

For each page listed, do one of two things, and record which in the release PR's **Priority pages** section (Step 7):

- **Re-validate it.** Read it against the product as this release ships it: every setting and its default, cmdlet and parameter, REST route, portal label, and claim about behaviour (ACC-4), paying most attention to what this release's changelog entries changed. Correct what is wrong in place (MNT-1, MNT-2), then set `validated: v<version>`. Commit these on `release/v<version>` with the other documentation changes.
- **Defer it,** with a one-line reason, when re-validating it would hold the release up for no good reason (the page is untouched by anything in this release, say, and was validated one release ago). It keeps its older `validated:`, so the next release lists it again. Never defer a page that this release's changes touch.

`Test-DocsConformance.ps1` refuses a `validated:` later than `VERSION`, so the pages can only name the new version once Step 1 has run; that happens in the same pull request, so CI sees them agree.

## Step 1: Update VERSION File

Write the new version (without `v` prefix) to the `VERSION` file:
```
echo "<version>" > VERSION
```

## Step 2: Update CHANGELOG.md

1. Read the current `CHANGELOG.md`
2. Replace `## [Unreleased]` with:
   ```
   ## [Unreleased]

   ## [<version>] - <today's date in YYYY-MM-DD format>
   ```
   This preserves an empty Unreleased section above the new version.
3. Update the comparison links at the bottom of the file:
   - Change the `[Unreleased]` link to compare against the new tag:
     ```
     [Unreleased]: https://github.com/TetronIO/JIM/compare/v<version>...HEAD
     ```
   - Add a new version comparison link between `[Unreleased]` and the previous version:
     ```
     [<version>]: https://github.com/TetronIO/JIM/compare/v<previous-version>...v<version>
     ```

## Step 3: Update PowerShell Manifest

Edit `src/JIM.PowerShell/JIM.psd1`:
- Update `ModuleVersion` to the numeric part of the version (e.g., `0.4.0`)
- If the version has a prerelease suffix (e.g., `0.4.0-alpha`), uncomment/set `Prerelease = 'alpha'`
- If the version is stable (no suffix), ensure `Prerelease` is commented out

## Step 4: Freeze the Released Migrations

Every migration shipping in this release becomes immutable the moment a customer applies it, so record the set in the released-migrations manifest:

```bash
pwsh -File ./scripts/Update-ReleasedMigrationsManifest.ps1 -Version <version>
```

This appends every not-yet-listed migration (id, content hashes, this version) to `src/JIM.PostgresData/Migrations/released-migrations.lock`. From then on, `ReleasedMigrationImmutabilityTests` (JIM.Worker.Tests) fails the build if a listed migration is renamed, regenerated, edited or deleted, or if a new migration's timestamp sorts before the newest listed one. The script is idempotent and refuses to run if a frozen migration has already been changed; if it refuses, stop the release and investigate.

## Step 5: Present Summary for Review

Show the user:
1. The version being released
2. A diff summary of all changes (`git diff --stat`)
3. The full changelog section for the new version
4. The priority pages re-validated, and each one deferred with its reason
5. Ask for confirmation before committing

## Step 6: Commit on a Release Branch

The `main` branch is protected and rejects direct pushes. The release commit must land on `main` via a PR.

If you have not already created a release branch (e.g. for documentation updates earlier), create one now and commit the release files:

```bash
git checkout -b release/v<version>
git add VERSION CHANGELOG.md src/JIM.PowerShell/JIM.psd1 src/JIM.PostgresData/Migrations/released-migrations.lock
git commit -m "Release v<version>"
```

If you are already on `release/v<version>` from the documentation step, add the release files to a separate commit on the same branch.

## Step 7: Open the Release PR

Push the release branch and open a PR to `main`:

```bash
git push -u origin release/v<version>
gh pr create --title "Release v<version>" --body "$(cat <<'EOF'
## Summary

Release commit for v<version>.

Updates:
- `VERSION`: <previous> → <version>
- `CHANGELOG.md`: new `[<version>] - <date>` section + comparison links
- `src/JIM.PowerShell/JIM.psd1`: `ModuleVersion` → `<version>`

## Priority pages

- Re-validated against v<version>: <pages>
- Deferred: <page>: <reason> (one line each; "none" if none)

## Test plan

- [ ] CI passes (build, test, scan, code review, container scan, dependency scan)
- [ ] Tag `v<version>` will be created on the merge commit after this PR is merged
EOF
)"
```

Wait for all required status checks to pass (read the current list from the ruleset; see root `CLAUDE.md` > Merging via gh CLI), then merge the PR. Use a **merge commit** or **squash** — do not rebase, because the tag in Step 8 must point at a commit that is on `main`. After merge, switch back to `main` and pull:

```bash
git checkout main
git pull origin main
```

## Step 8: Tag the Merge Commit and Push the Tag

The release workflow runs on tag push. It will build and publish artefacts from whatever commit the tag points at, so the tag must point at a commit that is on `main`.

**Gate (only while `JIM_AD_LAB_GATE_ENFORCED` is `true`; see Pre-Flight check 6): the Active Directory lab must have passed on this exact commit, before you tag it.** The release commit is new, so no nightly has tested it and it has no `jim-ad-lab` status. Dispatch the lab on it and wait (the full suite at Medium takes up to four hours; this is the expected cost of the gate), then run the gate script on the commit that will be tagged:

```bash
git rev-parse HEAD                       # the merge commit; this is the SHA the tag will point at
./scripts/Start-AdLabRun.ps1    # waits for the lab to be free, then runs on the head of main, which must still be that commit
gh run list --workflow ad-lab.yml --limit 1   # then: gh run watch <run-id>
pwsh -File ./scripts/Test-ReleaseGate.ps1 -Context jim-ad-lab -Sha "$(git rev-parse HEAD)"
pwsh -File ./scripts/Test-ReleaseGate.ps1 -Context jim-ad-lab-adfs -Sha "$(git rev-parse HEAD)"   # only while JIM_AD_LAB_ADFS_GATE_ENFORCED is true
pwsh -File ./scripts/Test-ReleaseGate.ps1 -Context jim-sso-entra -Sha "$(git rev-parse HEAD)"     # only while JIM_SSO_ENTRA_GATE_ENFORCED is true
```

The dispatch tests whatever `main` points at when it starts, so nothing else may merge between the release PR and the tag; if `main` has moved, stop and ask the user (tagging a later commit would ship changes the changelog does not describe). Do NOT tag until the script exits 0. If it exits 1, tell the user the state and the run link it prints; the remedy is a fix and another dispatched run, and there is no override. Pushing the tag anyway achieves nothing: the release-gates job at the head of `release.yml` runs the same script and stops the release before any image is built. The same dispatched run posts `jim-ad-lab-adfs` and `jim-sso-entra`, which the release-gates job checks the same way.

**Gate (only while `JIM_PRE_RELEASE_GATE_ENFORCED` is `true`; see Pre-Flight check 7): the pre-release integration suite must have passed on this exact commit, before you tag it.** Merging the release PR started `pre-release.yml` on the merge commit by itself (it runs on every push to `main` that changes `VERSION`), so do not dispatch it; find that run, wait for it (about 1h 45m; start the lab dispatch above first so the two overlap), then check:

```bash
gh run list --workflow pre-release.yml --limit 1 --json databaseId,headSha,status   # headSha must be the merge commit
gh run watch <run-id>
pwsh -File ./scripts/Test-ReleaseGate.ps1 -Context jim-pre-release -Sha "$(git rev-parse HEAD)"
```

If no run started (`VERSION` unchanged, or the run was cancelled), dispatch one with `gh workflow run pre-release.yml --ref main -f screenshots=true` (a dispatch captures the release's screenshots only when asked to). Do NOT tag until the script exits 0; on exit 1, tell the user the state and run link it prints. The remedy is a fix and another run, never a way round the gate: the release-gates job in `release.yml` runs the same script.

**Gate (only while `JIM_DEPLOY_LAB_GATE_ENFORCED` is `true`; see Pre-Flight check 8): the deployment lab must have passed on this exact commit, before you tag it.** Merging the release PR started `deploy-lab.yml` on the merge commit by itself (like `pre-release.yml`, it runs on every push to `main` that changes `VERSION`), so do not dispatch it; find that run, wait for it (about 65 minutes, inside the pre-release suite's time), then check:

```bash
gh run list --workflow deploy-lab.yml --limit 1 --json databaseId,headSha,status   # headSha must be the merge commit
gh run watch <run-id>
pwsh -File ./scripts/Test-ReleaseGate.ps1 -Context jim-deploy-lab -Sha "$(git rev-parse HEAD)"
```

If no run started, dispatch one with `gh workflow run deploy-lab.yml --ref main`. Do NOT tag until the script exits 0; on exit 1, tell the user the state and run link it prints. The remedy is a fix and another run: the release-gates job in `release.yml` runs the same script.

JIM enforces signed tags (`tag.forceSignAnnotated=true`), so use `git tag -a -m`, not a lightweight tag:

```bash
git tag -a v<version> -m "Release v<version>"
```

**Ask the user for confirmation before pushing the tag.** This is the point of no return — pushing the tag triggers PSGallery publishing, container image push, and GitHub Release creation, all of which are externally visible.

```bash
git push origin v<version>
```

**Immediately after pushing the tag, authorise it on the self-hosted runner group.** The release workflow's jobs run on the self-hosted runner via the `tetron-trusted` org runner group (id 3), whose workflow allowlist pins `release.yml` to a specific tag ref. The API rejects refs that do not exist yet, so this can only happen after the tag push; until it happens, every release job sits queued waiting for a runner. Requires `gh` authenticated with the `admin:org` scope:

```bash
KEEP=$(gh api orgs/TetronIO/actions/runner-groups/3 --jq '[.selected_workflows[] | select(startswith("TetronIO/JIM/.github/workflows/release.yml@") | not)]')
jq -n --argjson keep "$KEEP" '{selected_workflows: ($keep + ["TetronIO/JIM/.github/workflows/release.yml@refs/tags/v<version>"])}' \
  | gh api -X PATCH orgs/TetronIO/actions/runner-groups/3 --input - --jq '.selected_workflows'
```

Confirm the output lists the new tag, then watch the release run's jobs leave "queued". If they are still queued after a couple of minutes, cancel and re-run the workflow run; a run queued under the old allowlist can fail to re-match (observed with the group's initial rollout).

The tag-push triggers the release workflow which:
1. Validates the build and runs all tests
2. Builds and pushes Docker images to `ghcr.io/tetronio/jim-{web,worker,scheduler}:<version>`
3. Publishes the PowerShell module to PSGallery
4. Creates an air-gapped deployment bundle
5. Attaches standalone deployment files to the release (`docker-compose.yml`, `docker-compose.production.yml`, and `.env.example` published as `default.env.example`)
6. Creates a GitHub Release with all assets
7. Merges the release's screenshot pull requests on junctional.io and tetron.io (stable releases only)

## Step 9: Post-Release Verification

Tell the user to verify after the workflow completes:
- [ ] GitHub Release page has the bundle, checksums, and standalone deployment files
- [ ] Docker images are available: `ghcr.io/tetronio/jim-web:<version>`, etc.
- [ ] PowerShell module is available on PSGallery: `Install-Module JIM -RequiredVersion <version>`
- [ ] The `setup.sh` installer detects the new release
- [ ] The screenshots are live: junctional.io's product tour and tetron.io's homepage show the v<version> images. The `jim-screenshots` job (in the release commit's `jim-pre-release` run) opened a pull request on each site, and the release run's `publish-screenshots` job merges them, or `jim-screenshots` does if it finished after the release. Nothing needs merging by hand unless the release run's `publish-screenshots` job is red, or `jim-screenshots` is, naming why a pull request was not merged; fix that, then re-run that job, or merge the pull request. If `jim-screenshots` failed, its run says why; re-run that job alone. (`engineering/RELEASE_PROCESS.md` > Product Tour Screenshots)
- [ ] Not blocking: if this release changed what a tour image shows, check that step's alt text on junctional.io still describes it, in both dictionaries. Alt text is not updated automatically.

Provide the Actions URL for monitoring:
```
https://github.com/TetronIO/JIM/actions
```

## Step 10: Long-form Release Announcement (GitHub Discussions)

The curated `CHANGELOG.md` / GitHub Release notes are intentionally terse. The detail that does not fit there (performance work, test-coverage expansion, internal hardening) has a home here instead: a long-form announcement in GitHub Discussions. The difference from the changelog is **depth and length, not audience** — the announcement is just as public and customer-facing as the changelog, only more expansive. This is where the entries the Changelog Validation step removed can resurface, reframed as outcomes.

**Audience guardrail (do not get this wrong):** the announcement is public, customer-facing content. Do NOT write anything that frames it as internal, behind-the-scenes, or for a different/"external" reader, and do NOT contrast it against the changelog on the basis of who reads it (e.g. "the changelog stays customer-facing, so X lives here instead" wrongly implies this post is not). Frame the "Under the hood" section by depth ("beyond the headline features, this release also included…"), never by audience.

**Prerequisites:** Discussions enabled on the repo with an **Announcements** category (maintainer-post-only, which suits release notes), and `gh` authenticated with permission to create discussions. If Discussions is disabled or the user does not want an announcement for this release, skip this step; it is additive.

1. **Draft the announcement.** You write it (you have the full context at release time). Synthesise it from the curated `[<version>]` changelog section, the full commit range (`git log <previous-tag>..v<version> --no-merges`), and the merged PR titles/bodies in that range. Write it in the JIM product-team voice, more expansive than the changelog, with sections roughly like:
   - a one-paragraph headline ("what's in v<version>");
   - **What's new** — the customer-facing features, each expanded with why it matters and a short example where useful;
   - **Fixes** — notable corrected behaviour;
   - **Under the hood** — the engineering, performance, quality, and testing improvements that were (rightly) kept out of the changelog, reframed as outcomes ("X is now faster / more robust") rather than internal method names;
   - **Upgrade notes** — anything an operator must know (e.g. a licence change, a config change);
   - links to the GitHub Release and the full changelog.

   **Emoji on every feature heading (house style, enforced).** Each `###` heading opens with one emoji that fits its topic, e.g. `### 📬 Exchange recipient provisioning`, `### 🔑 Initial Passwords where you expect them`. Reuse an earlier post's emoji when the topic recurs (🌐 SCIM, 🧩 auxiliary classes, 🔍 causality, 🔮 previews). `##` section headings stay plain. `Publish-ReleaseDiscussion.ps1` refuses a body with a plain `###` heading, so the `-WhatIf` dry run catches it. (Rule added after the v0.16.0 to v0.18.0 posts went out without the emoji v0.15.0 had.)

   Write it to `/tmp/release-discussion-v<version>.md` (outside the repo; do NOT commit it).

2. **Human review is mandatory.** This is public, customer-facing, AI-drafted content. Present the draft path to the user and ask them to review and edit `/tmp/release-discussion-v<version>.md` before anything is posted. Do NOT post unreviewed; there is no "draft" state in GitHub Discussions, so review happens before publishing, not after.

3. **Post it once approved:**
   ```
   # Dry run first to confirm the repository and Announcements category resolve:
   pwsh -File ./scripts/Publish-ReleaseDiscussion.ps1 -Title "JIM v<version>" -BodyFile /tmp/release-discussion-v<version>.md -WhatIf
   # Then post:
   pwsh -File ./scripts/Publish-ReleaseDiscussion.ps1 -Title "JIM v<version>" -BodyFile /tmp/release-discussion-v<version>.md
   ```
   The script resolves the category and prints the published discussion URL.

4. **Cross-link** (optional): append the discussion URL to the GitHub Release notes (`gh release edit v<version>`) so readers can find the long-form write-up, and report the URL to the user.

## Recovery: PR rejected after release commit was made

If you created the release commit and tried to push directly to `main` (e.g. with `git push origin main --tags`), the tag will push but `main` will be rejected by branch protection. To recover:

1. The tag is now on the remote and the release workflow has likely already started. **Do not delete the tag** unless the workflow has clearly failed — letting it run is usually safer than re-tagging.
2. Push the release commit to a release branch and open the PR (Step 7 above) so `main` catches up to the published release.
3. Once the PR merges, `main` aligns with what was published.
