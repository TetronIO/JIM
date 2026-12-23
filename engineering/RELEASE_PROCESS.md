# JIM Release Process

This document describes how to create releases of JIM, including support for air-gapped deployments.

## Overview

JIM uses a tag-based release workflow. When we push a tag like `v0.2.0`, the GitHub Actions workflow automatically:

1. Refuses to continue unless the tagged commit has a green `jim-ad-lab` commit status (the Active Directory lab gate, below), a green `jim-ad-lab-adfs` commit status (its AD FS gate, below), a green `jim-sso-entra` commit status (its Entra ID gate, below), a green `jim-pre-release` commit status (the pre-release integration gate, below) and a green `jim-deploy-lab` commit status (the deployment lab gate, below)
2. Validates the build and runs all tests
3. Builds and pushes Docker images to GitHub Container Registry (ghcr.io), then checks each can be pulled without signing in (`scripts/Test-PublicImage.ps1`), as the installer pulls them: a new package on ghcr.io starts private, which fails every online install (v0.17.0 shipped that way). A private image holds back the GitHub Release; make the package public (organisation Settings, Packages, the package's settings, Change visibility) and re-run the job
4. Publishes the PowerShell module to PSGallery
5. Creates an air-gapped deployment bundle
6. Creates a GitHub Release with all assets, as a draft, and publishes it once every uploaded file has the SHA-256 of the one built (`scripts/Publish-VerifiedRelease.ps1`); a file that differs is uploaded again. v1.1.1's bundle was published truncated by an upload that reported success (#3384)
7. Starts the deployment lab's online cells against the published release (stable releases only; see the deployment lab gate, below)

## The Active Directory Lab Gate

A release is refused unless the exact commit being tagged has a `success` commit status named `jim-ad-lab`. The status is posted by `.github/workflows/ad-lab.yml`, which runs every Active Directory-family integration scenario, and the connector's `RequiresActiveDirectory` probes, against three real Windows Server domain controllers on the Hyper-V lab (`test/integration/ad-lab/README.md`), nightly on `main` and on demand. The gate exists so that a customer's Active Directory is never the first one JIM has met.

- **It is enforced twice.** The `/release` skill runs `scripts/Test-ReleaseGate.ps1 -Context jim-ad-lab` before it tags, and the release-gates job at the head of `release.yml` runs the same script, which every other release job needs, so nothing is built or published for a commit the lab has not passed.
- **It is switched on.** The release-gates job, and the `/release` skill's check, run only while the repository variable `JIM_AD_LAB_GATE_ENFORCED` is `true`, which it has been since the lab's first green run; with it unset, the job would pass and write a warning to the release run's summary instead.
- **Once enforced, there is no override.** That variable is the single switch (changing it needs repository admin); no flag or label skips the gate. The remedy for a red or missing status is a fix and a dispatched re-run.
- **The status belongs to one SHA.** A green night on the commit before the release commit says nothing about the release commit, so the release commit (the merge commit of the release pull request) needs its own dispatched run before it is tagged. That wait, up to four hours for the full suite at the Medium template, is the expected cost of the gate. Nothing else may merge to `main` between the release pull request and the tag, or the dispatched run tests a different commit.
- **Reading a result:** `pwsh -File ./scripts/Test-ReleaseGate.ps1 -Context jim-ad-lab -Sha <full sha>` exits 0 only for `success`; otherwise it exits 1 and prints the state (or "not reported"), the run link and the remedy. The commit status's description carries the scenario count and the domain controller operating system build, and each run uploads the regression report and `dc-builds.json` as artefacts.
- **The lab is patched by rebuild** (`ad-lab-rebuild.yml`, after each Patch Tuesday), so a red night after a rebuild is attributable to the Windows update or to JIM: the build is in every run's record.
- **The lab runner is in its own runner group.** It is the only runner in a dedicated `jim-ad-lab` runner group (repository access `TetronIO/JIM` only; workflow allowlist exactly `ad-lab.yml` and `ad-lab-rebuild.yml` at `refs/heads/main`), not in `tetron-trusted`: a runner carrying the default labels there would be offered ordinary `ci.yml` push jobs, which need `sudo pwsh` and a larger machine. It also means the gate itself never needs the lab: the release-gates job runs on the ordinary release runners and only reads a commit status. Dispatching `ad-lab.yml` from a branch other than `main` is refused by that allowlist unless the branch ref has been added to it (as a release tag is added to `tetron-trusted` in the steps below), which is one more reason to dispatch the release commit on `main`.

### Its AD FS gate

The same `ad-lab.yml` run also signs people in to JIM through the lab's real AD FS server (portal sign-in, the initial administrator, `/api`, `Connect-JIM`, an account renamed in Active Directory, an employee with no JIM role refused every Administrator API, and the API reference's Try It; #2441, #2594) and posts the result as a commit status of its own, `jim-ad-lab-adfs`, so a sign-in failure never turns the LDAP result red or the reverse. A release is refused unless the commit being tagged has a `success` `jim-ad-lab-adfs` status as well. The checks are Scenario 031, which the run reports apart from the LDAP scenarios.

- **One run answers all three gates.** The dispatched lab run on the release commit posts `jim-ad-lab`, `jim-ad-lab-adfs` and `jim-sso-entra`; there is nothing more to dispatch.
- **It is enforced twice, behind its own switch:** the `/release` skill runs `scripts/Test-ReleaseGate.ps1 -Context jim-ad-lab-adfs` before it tags, and the release-gates job in `release.yml` runs the same script, which `validate` needs. Both run only while the repository variable `JIM_AD_LAB_ADFS_GATE_ENFORCED` is `true`, which it has been since the checks' first green run. There is no override.

## The Entra ID Sign-In Gate

The same `ad-lab.yml` run also signs people in to JIM through Microsoft Entra ID, against the JIM test tenant (`tetronjim.onmicrosoft.com`; portal sign-in, the initial administrator from `oid`, `Connect-JIM` and its version 2 access token on `/api`, a person with no JIM identity, the API reference's Try It, and `Register-JIMIdentityProvider` finding its registration right; #2367), and posts the result as a commit status of its own, `jim-sso-entra`, so an Entra ID or tenant outage is visible as exactly that and never turns another result red. A release is refused unless the commit being tagged has a `success` `jim-sso-entra` status as well. The checks are Scenario 035.

- **It is enforced twice, behind its own switch:** the `/release` skill runs `scripts/Test-ReleaseGate.ps1 -Context jim-sso-entra` before it tags, and the release-gates job in `release.yml` runs the same script, which `validate` needs. Both run only while the repository variable `JIM_SSO_ENTRA_GATE_ENFORCED` is `true`, which it has been since the checks' first green run. There is no override.
- **What it needs:** the lab host reaching `login.microsoftonline.com` and `graph.microsoft.com`, and the `jim-ad-lab` environment's Entra ID settings (Scenario 035 in `INTEGRATION_TESTING.md`). No Graph secret is stored: the CI app's federated credential trusts GitHub's OIDC token for that environment.

## The Pre-Release Integration Gate

A release is also refused unless the exact commit being tagged has a `success` commit status named `jim-pre-release`. The status is posted by `.github/workflows/pre-release.yml`, which runs the full pre-release integration suite (`Run-IntegrationTests.ps1 -PreRelease -Parallel`: every scenario against Samba AD, OpenLDAP and 389 Directory Server, about 1h 45m) on a dedicated self-hosted runner, and which pauses that host's other runners while it runs (see the workflow's header). It closes the gap described in [#518](https://github.com/TetronIO/JIM/issues/518): without it, a release could be cut without the integration suite ever running.

- **It starts by itself.** The workflow runs on every push to `main` that changes `VERSION`, and only a release pull request does, so merging the release PR starts the suite on the release commit (the merge commit) with nothing to dispatch. It can also be dispatched, to re-run after a fix.
- **It is enforced twice, behind one switch,** exactly as the Active Directory lab gate is: the `/release` skill runs `scripts/Test-ReleaseGate.ps1 -Context jim-pre-release` before it tags, and the release-gates job in `release.yml` runs the same script, which `validate` (and so every other release job) needs. Both run only while the repository variable `JIM_PRE_RELEASE_GATE_ENFORCED` is `true`, which it has been since the suite's first green run (unset, the job would pass with a warning in the release run's summary). There is no override; the remedy for a red run is a fix and another run.
- **The status belongs to one SHA,** so nothing else may merge to `main` between the release PR and the tag (the same rule as the lab gate; a later commit would be untested and undescribed by the changelog).
- **Reading a result:** `pwsh -File ./scripts/Test-ReleaseGate.ps1 -Context jim-pre-release -Sha <full sha>` exits 0 only for `success`; otherwise it exits 1 and prints the state (or "not reported"), the run link and the remedy. The status description carries the scenario counts ("51/53 scenario runs passed across 3 directory passes"); each run's job summary has a per-directory table, and its artefact holds the regression reports and logs for 30 days.
- **Both gates share one implementation,** `scripts/ReleaseGate.ps1`; each gate script fixes its own context and remedy, so neither can be pointed at another status.
- **The two suites overlap.** The lab runs on the Hyper-V host and this suite on its own runner, so a release waits for the slower of the two rather than their sum.

## The Deployment Lab Gate

A release is also refused unless the exact commit being tagged has a `success` commit status named `jim-deploy-lab`. The status is posted by `.github/workflows/deploy-lab.yml`, which builds a release bundle from the commit and installs and upgrades it the way customers do, on fresh air-gapped VMs on the deployment lab host (`test/ci/deployment/lab/README.md`): Docker with both image stores, rootful and rootless Podman, Ubuntu 24.04 and AlmaLinux 9 with SELinux enforcing; upgrades from the latest release with a rollback by the guide, and from every earlier release back to v0.16.0 straight to this one, skipping the releases in between, as the installer supports (#2653); the installer's refusals, re-runs and certificate options; an external PostgreSQL server; and a soak of restarts and reboots. It closes the gap [#1876](https://github.com/TetronIO/JIM/issues/1876) found: CI's `deployment-boot` job installs on one host with internet access, so a release could otherwise ship an installer, upgrade or rollback that had never run on a customer-like host.

- **It starts by itself,** nightly on `main` and on every push to `main` that changes `VERSION`, as the pre-release suite does, so merging the release PR starts it on the release commit with nothing to dispatch. It can also be dispatched (`gh workflow run deploy-lab.yml --ref main`), with a choice of cells.
- **It is enforced twice, behind one switch,** like the other gates: the `/release` skill runs `scripts/Test-ReleaseGate.ps1 -Context jim-deploy-lab` before it tags, and the release-gates job in `release.yml` runs the same script, which `validate` needs. Both run only while the repository variable `JIM_DEPLOY_LAB_GATE_ENFORCED` is `true`, which it has been since the lab's first green run in Actions. There is no override.
- **Reading a result:** `pwsh -File ./scripts/Test-ReleaseGate.ps1 -Context jim-deploy-lab -Sha <full sha>` exits 0 only for `success`. The status description carries the cell count ("35 of 35 cells passed"); each run's job summary holds the full report, and its artefact every cell's logs for 30 days.
- **A missing runner is reported, not silent.** Each lab gate runs on a dedicated self-hosted runner. If that runner is gone (GitHub deletes one that has been offline for 14 days), the nightly job waits 24 hours and GitHub cancels it, without posting a status.

  `.github/workflows/lab-runner-watch.yml` watches `ad-lab.yml`, `ad-lab-rebuild.yml`, `deploy-lab.yml` and `pre-release.yml`. When a job of theirs is cancelled at that 24-hour limit, it opens a `Lab runner missing: …` issue, one per workflow, and comments on it each further night until the issue is closed. It ignores runs cancelled by a person or displaced in a concurrency group.

  This watch was added after the deployment lab went 25 nights without a run in late 2026 ([#3341](https://github.com/TetronIO/JIM/issues/3341)).
- **It overlaps the others.** It runs on its own host in about 65 minutes, so it finishes well inside the pre-release suite's time and adds nothing to a release's wait.

## Release History

The canonical release history lives in [`CHANGELOG.md`](../CHANGELOG.md), which has structured per-version notes (Added / Changed / Fixed / Performance / Security) for every release, with comparison links between versions.

## Version Management

### VERSION File

The `VERSION` file in the repository root is the single source of truth for the version number. It contains just the version string (e.g., `0.2.0`).

All .NET projects automatically read this version via `Directory.Build.props`, so you only need to update one file.

> **Note:** The PowerShell module manifest (`src/JIM.PowerShell/JIM.psd1`) must be updated manually when changing versions. The `ModuleVersion` field in the manifest is not automatically synchronised with the VERSION file. This is a known gap - future work could automate this via a pre-release script or GitHub Action.

### Updating the Version

1. Edit the `VERSION` file with the new version number
2. Update the PowerShell manifest (`src/JIM.PowerShell/JIM.psd1`) - change `ModuleVersion`
3. Update `CHANGELOG.md` with the release notes
4. Commit all changes
5. Create and push a tag matching the version

```bash
# Update VERSION file
echo "0.3.0" > VERSION

# Update PowerShell manifest (manually edit ModuleVersion in JIM.psd1)
# src/JIM.PowerShell/JIM.psd1: ModuleVersion = '0.3.0'

# Update CHANGELOG.md (move Unreleased items to new version section)

# Commit
git add VERSION CHANGELOG.md src/JIM.PowerShell/JIM.psd1
git commit -m "Bump version to 0.3.0"

# Create and push tag
git tag v0.3.0
git push origin main --tags
```

## Creating a Release

### Prerequisites

1. **PSGALLERY_API_KEY** secret configured in GitHub repository settings (for PowerShell module publishing)
2. Write access to push tags
3. All tests passing on main branch

### Steps

1. **Review pinned Docker dependencies**: merge any open Dependabot base-image digest PR and any open `apt-pin-check` or `openssl-pin-check` PR before tagging, so the release ships the newest base image, current apt pins and OpenSSL's latest 3.5 core library. Nothing needs checking by hand beyond that: every production stage runs `apt-get upgrade` before its pinned installs, so a stale pin fails the image build rather than shipping, and the `scan-images` CI job builds and scans every production image on each push to `main`, failing on any fixable HIGH/CRITICAL CVE. Confirm the latest `main` run is green. To inspect the archive's current versions for a pin by hand (the `apt-pin-check` workflow does this daily):
   ```bash
   pwsh -File ./.github/scripts/check-apt-pins.ps1
   ```

2. **Re-validate the priority docs pages**: each records the release it was last checked against (`validated: vX.Y.Z`; PRI-1 in [`DOCUMENTATION_STANDARD.md`](DOCUMENTATION_STANDARD.md)). List those due:
   ```bash
   pwsh ./scripts/Get-DocsDueForValidation.ps1 -Version <version>
   ```
   Re-validate each page listed (read it against the product as this release ships it, correct it, and set `validated: v<version>`), or defer it with a one-line reason in the release pull request. A deferred page is listed again at the next release.

3. **Update the changelog**: Move items from `[Unreleased]` to a new version section in `CHANGELOG.md`

4. **Update the version**: Edit the `VERSION` file

5. **Freeze the released migrations**: run `pwsh -File ./scripts/Update-ReleasedMigrationsManifest.ps1 -Version <version>` to append every migration shipping in this release to `src/JIM.PostgresData/Migrations/released-migrations.lock`. A listed migration has been applied to customer databases and is immutable; `ReleasedMigrationImmutabilityTests` (JIM.Worker.Tests) fails the build if one is later renamed, regenerated, edited or deleted, or if a new migration is sequenced before the newest released one. The script refuses to run if a frozen migration has already been changed; stop the release and investigate if it does.

6. **Commit changes**:
   ```bash
   git add VERSION CHANGELOG.md src/JIM.PostgresData/Migrations/released-migrations.lock
   git commit -m "Release v0.3.0"
   git push origin main
   ```

7. **Pass the release gates.** Do not tag before each enforced gate's script exits 0 for the release commit; `release.yml` would refuse the release anyway.

   **The pre-release integration gate** (only while `JIM_PRE_RELEASE_GATE_ENFORCED` is `true`): merging the release PR started `pre-release.yml` on the release commit by itself. Wait for it (about 1h 45m), then check:
   ```bash
   gh run watch "$(gh run list --workflow pre-release.yml --limit 1 --json databaseId --jq '.[0].databaseId')"
   pwsh -File ./scripts/Test-ReleaseGate.ps1 -Context jim-pre-release -Sha "$(git rev-parse origin/main)"
   ```

   **The Active Directory lab gate** (only while `JIM_AD_LAB_GATE_ENFORCED` is `true`; check with `gh variable get JIM_AD_LAB_GATE_ENFORCED`, and skip it while it is unset): once the release commit is on `main`, dispatch the lab on it and wait for it to finish, then confirm the gate script passes for that commit. Dispatch it as soon as the release PR merges, so it runs alongside the pre-release suite.
   ```bash
   ./scripts/Start-AdLabRun.ps1        # waits for the lab to be free, then runs on the head of main: it must be the release commit
   gh run watch "$(gh run list --workflow ad-lab.yml --limit 1 --json databaseId --jq '.[0].databaseId')"
   pwsh -File ./scripts/Test-ReleaseGate.ps1 -Context jim-ad-lab -Sha "$(git rev-parse origin/main)"
   # only while JIM_AD_LAB_ADFS_GATE_ENFORCED is true: the same run's AD FS sign-in checks
   pwsh -File ./scripts/Test-ReleaseGate.ps1 -Context jim-ad-lab-adfs -Sha "$(git rev-parse origin/main)"
   ```
   If either script exits 1 it names the state and the run; fix the cause, run that workflow again and re-check. Once enforced, there is no override.

8. **Create the release tag**:
   ```bash
   git tag v0.3.0
   git push origin v0.3.0
   ```

9. **Authorise the tag on the self-hosted runner group**: the release workflow runs on the self-hosted runner, and the `tetron-trusted` org runner group's workflow allowlist pins `release.yml` to a specific tag ref (the API refuses refs that do not exist, so this must follow the tag push). Until this is done the release jobs sit queued. The `/release` skill carries the exact `gh api` command; it needs the `admin:org` scope.

10. **Monitor the workflow**: The release workflow will run automatically. Check the Actions tab for progress.

11. **Verify the release**: Once complete, verify:
   - GitHub Release page has the bundle, its own checksum file (`jim-release-X.Y.Z.tar.gz.sha256`, so an air-gapped site can check the archive before carrying it in, #1942), the bundle's `checksums.sha256`, and standalone deployment files (`docker-compose.yml`, `docker-compose.production.yml`, `.env.example` published as `default.env.example`, the installer, `setup.sh`, and the Podman files: `jim.yaml`, `jim-database.yaml`, `jim-config.yaml`, `jim-secrets.yaml`, `jim.kube`, `jim-database.kube` and `jim.network`)
   - Docker images are available at `ghcr.io/tetronio/jim-web:0.3.0` (etc.)
   - PowerShell module is available on PSGallery

## Air-Gapped Deployments

JIM supports deployment into air-gapped (disconnected) environments where there is no Internet access.

### Release Bundle Contents

The release bundle (`jim-release-X.Y.Z.tar.gz`), built by `scripts/Build-ReleaseBundle.ps1`, contains:

```
jim-release-X.Y.Z/
+-- setup.sh                  # The installer (deploy/setup.sh); run inside the bundle, it installs from it
+-- VERSION                   # The version the bundle installs; the installer reads it
+-- docker-images/
|   +-- jim-web.tar           # Docker image for web/API service
|   +-- jim-worker.tar        # Docker image for worker service
|   +-- jim-scheduler.tar     # Docker image for scheduler service
|   +-- postgres-18.tar       # PostgreSQL image (if IncludePostgres)
|   +-- postgres-18.image-ids # Its image ID (config digest), for installing on Docker's classic image store
+-- compose/
|   +-- docker-compose.yml    # Main compose file
|   +-- docker-compose.production.yml  # Production override (pre-built images, HTTPS)
|   +-- .env.example          # Environment template
+-- podman/                   # Podman files, rendered by scripts/Build-PodmanFiles.ps1 with this release's image references
|   +-- jim.yaml              # The JIM pod (web, worker, scheduler)
|   +-- jim-database.yaml     # The bundled PostgreSQL pod (optional)
|   +-- jim-config.yaml       # Settings (ConfigMap)
|   +-- jim-secrets.yaml      # Secrets template
|   +-- quadlet/
|       +-- jim.kube          # Quadlet units systemd runs the pods from
|       +-- jim-database.kube
|       +-- jim.network
+-- powershell/
|   +-- JIM/                  # PowerShell module directory
+-- docs/
|   +-- README.md
|   +-- CHANGELOG.md
|   +-- INSTALL.md            # Installation instructions, generated by the build script
+-- checksums.sha256          # SHA256 checksums for verification
+-- README.txt                # Quick start guide
```

`docker-compose.override.yml` is deliberately absent: it holds development-only settings, and Docker Compose applies it to any command run without `-f` in the same folder.

### Deploying in an Air-Gapped Environment

The customer procedure has one home: [Deployment Guide > Air-Gapped Deployment](../docs/administration/deployment.md#air-gapped-deployment), with the offline copy in the bundle's `docs/INSTALL.md`. In short, the installer runs inside the extracted bundle (`sudo ./setup.sh`), loads the images, installs in `/opt/jim` and starts JIM with `--pull never`, so nothing is downloaded. Change the procedure there and in `Build-ReleaseBundle.ps1`, not here.

### Air-Gapped Network Checklist

The canonical air-gapped go-live checklist is maintained in the [Deployment Guide](../docs/administration/deployment.md#air-gapped-network-checklist). Follow it there rather than duplicating it here, so the two cannot drift.

### Building a Release Bundle Locally

You can build a release bundle locally for testing:

```powershell
# Build with current images
./scripts/Build-ReleaseBundle.ps1 -Version 0.2.0 -OutputPath ./release

# Skip image export (faster, for testing bundle structure)
./scripts/Build-ReleaseBundle.ps1 -Version 0.2.0 -OutputPath ./release -SkipImageExport

# Include PostgreSQL image (larger bundle, ~1GB+)
./scripts/Build-ReleaseBundle.ps1 -Version 0.2.0 -OutputPath ./release -IncludePostgres
```

## Docker Images

### Image Names and Tags

Images are published to GitHub Container Registry:

| Service | Image |
|---------|-------|
| Web/API | `ghcr.io/tetronio/jim-web` |
| Worker | `ghcr.io/tetronio/jim-worker` |
| Scheduler | `ghcr.io/tetronio/jim-scheduler` |

Each release creates the following tags:
- `X.Y.Z` - Exact version (e.g., `0.2.0`)
- `X.Y` - Minor version (e.g., `0.2`)
- `latest` - Most recent release

### Using Published Images

To use published images instead of building locally, use the production compose override which removes `build:` stanzas and sets production restart policy:

```bash
# Set environment variables in .env
DOCKER_REGISTRY=ghcr.io/tetronio/
JIM_VERSION=0.3.0

# Start services with production override
docker compose -f docker-compose.yml -f docker-compose.production.yml --profile with-db up -d
```

The `docker-compose.production.yml` file lives in the repository's `deploy/` directory and is attached to each GitHub release (as a flat-named asset). It nullifies the `build:` contexts so Docker Compose pulls pre-built images from GHCR instead of attempting to build from source.

### Image Signing

All images are signed using [cosign](https://github.com/sigstore/cosign) for supply chain security. To verify an image:

```bash
cosign verify ghcr.io/tetronio/jim-web:0.2.0
```

## Product Tour Screenshots

Each release refreshes the screenshots on junctional.io's product tour, the JIM screenshot on tetron.io's homepage, and the homepage screenshot in this repository's README, without anyone capturing them by hand ([#582](https://github.com/TetronIO/JIM/issues/582); design in [`PRD_SCREENSHOT_AUTOMATION.md`](prd/done/PRD_SCREENSHOT_AUTOMATION.md)).

- **When:** the `jim-screenshots` job in `pre-release.yml` runs once the pre-release suite has passed, on the same runner and the same commit, the one the release tags. It cannot hold up a release: the gate reads the `jim-pre-release` status, already posted by then. It runs only when a release is being prepared: after a release pull request merges (the push that changes `VERSION`), or when the workflow is dispatched with its **screenshots** box ticked. A plain dispatch runs the suite alone, so the suite can be run at any time without touching either site. It is also skipped, with a warning, when `VERSION`'s tag already exists on another commit: that version has shipped, so the images would show unreleased code under its name and the site pull requests would merge at once.
- **What it does:** `Capture-Screenshots.ps1 -PrepareData` loads integration Scenario 8 at `Scale100k50Groups`, rebuilds the JIM services at the release version with the portal in Production mode, and captures every image in `scripts/screenshots/manifest.json` at its published size. The whole library (78 images) is kept as the run's artefact for 90 days.
- **What it refuses:** no one looks at the images before the sites show them, so the capture fails rather than publish an image at the wrong size, a blank one (its luminance barely varies), or a dark and light pair in the same theme (the light image is not clearly brighter); `scripts/screenshots/ScreenshotChecks.ps1` holds the last two checks and their thresholds. junctional.io is then built with the new images (`npm ci`, `npm run build`) before anything is committed, and tetron.io's pull request has its own check, the preview deployment, which builds the site with the new image.
- **Where the images go:** a pull request on junctional.io, `Product tour screenshots for JIM v<version>`, from the branch `screenshots/v<version>`, made by `scripts/screenshots/Publish-TourScreenshots.ps1` with the `jim-automation` app. It adds `src/assets/tour/v<version>/` with only the images the tour shows, sets `imageVersion` in both dictionaries, writes the homepage images to `public/assets/screenshots/` (fixed addresses, for links from outside the site such as JIM's README), and removes the folders no step uses any more. And a pull request on tetron.io, `JIM screenshot for JIM v<version>`, from its own `screenshots/v<version>` branch, made by `scripts/screenshots/Publish-TetronScreenshots.ps1`: it replaces `assets/images/homepage-dark.png`, the homepage hero, after checking a page still shows it. Each commit is made through GitHub's API, so it is signed. The two sites have their own steps, so one failing does not hold the other back.
- **When the sites change:** when the release is published, never before. `release.yml`'s `publish-screenshots` job runs `scripts/screenshots/Merge-ReleaseScreenshots.ps1` once the GitHub release exists, and merges each pull request once GitHub reports its checks passed (its mergeable state is `clean`; it waits up to 15 minutes). The tag can be pushed while `jim-screenshots` is still capturing, since the gate does not wait for it; in that case the job finds no pull request yet, says so in a notice, and `jim-screenshots` merges each pull request itself as it opens it, having found the release already published. Each site deploys on merge. A prerelease version's screenshots stay in the artefact; no pull request is opened.
- **The README:** it reads junctional.io's fixed addresses, but GitHub shows README images through its image proxy, which keeps its own copy (v0.18.0's README went on showing v0.17.0's images). Once junctional.io's pull request has merged, `scripts/screenshots/Clear-ReadmeScreenshotCache.ps1` waits (up to 30 minutes) until the site serves exactly the images its repository holds, purges the proxy's copies, and checks the proxy then serves the same bytes. `publish-screenshots` runs it as its last step; when `jim-screenshots` merges the pull request itself, it runs it there. junctional.io also serves those images with `Cache-Control: no-cache`, so the proxy revalidates even if a purge is missed. An image the site never serves, or the proxy still serves stale, fails the job; re-run it, or purge by hand with `curl -X PURGE <camo address>` (the `src` of the README's image on github.com).
- **What you do:** nothing, unless the run says otherwise. A pull request that cannot be merged (a failed check, a conflict) fails the release run's `publish-screenshots` job, with an error naming why; the release itself is already published and unaffected. Fix the cause, then re-run `publish-screenshots`, or merge the pull request by hand. To keep a release's screenshots off a site, close its pull request before the release is published. Each step's alt text on junctional.io is not updated automatically: when a release changes what a tour image shows, correct the step's `alt` in both dictionaries (the `/release` checklist reminds you).
- **Running it again:** re-run the `jim-screenshots` job alone, or dispatch `pre-release.yml` with **screenshots** ticked (which runs the suite first). It moves each branch to a fresh commit and updates the open pull requests rather than opening others, and merges them if the release is already published.
- **Locally:** `pwsh ./scripts/Capture-Screenshots.ps1 -Version v<version> -PrepareData` in the devcontainer (it needs 20+ GB for `Scale100k50Groups`), then `Publish-TourScreenshots.ps1 -DryRun -Build` against a junctional.io checkout, or `Publish-TetronScreenshots.ps1 -DryRun` against a tetron.io one, to see what the pull request would change.

**The runner, once** (TetronIO/ci-runners): Node.js 22 and Chromium's system libraries, from `scripts/toolchain/install-playwright-for-runner.sh` there; the job installs Playwright itself, at the version `.devcontainer/setup.sh` pins. When that pin (`PLAYWRIGHT_MCP_VERSION`) moves, re-run the host script with the new version, in case the new Chromium needs another library. The `jim-automation` app needs **Contents** and **Pull requests** write on junctional.io and tetron.io (`notify-site` needs only the first, on junctional.io); merging needs nothing more. Neither site may require an approving review on `main`, or the merge is refused. The first run builds the `Scale100k50Groups` OpenLDAP snapshot and the runner keeps it.

## API Reference Publication

Each release publishes an interactive Scalar API reference to the JIM documentation site at [docs.junctional.io/api/reference/](https://docs.junctional.io/api/reference/). The public reference is a snapshot that matches the currently-published JIM version, so consumers can explore the API surface without a running JIM instance.

**How it works:**

- The OpenAPI document is generated at Docker build time inside the `jim-web` image (`openapi-gen` stage). The generated `/app/wwwroot/api/openapi/v1.json` is baked into the final image, so every deployed instance serves the same document as the release.
- On release, the `docs` workflow extracts the baked-in `v1.json` from the released `jim-web` image tag, drops it into `docs/api/reference/` alongside the static Scalar shell, and deploys the MkDocs site to GitHub Pages.
- A manual `publish-api-reference` workflow is available for re-publishing outside of a release if the static page ever needs to be redeployed without cutting a new version.

**What to verify after release:**

- `https://docs.junctional.io/api/reference/` loads the Scalar interface and lists the latest endpoints added in this release
- The version label in the Scalar header matches the JIM release version
- Any newly-added endpoints documented in this release appear in the reference

## PowerShell Module

The JIM PowerShell module is automatically published to [PSGallery](https://www.powershellgallery.com/) on each release.

### Installing from PSGallery

```powershell
Install-Module -Name JIM
```

### Installing from Release Bundle

For air-gapped environments, copy the module from the release bundle:

```powershell
# From the extracted bundle
Copy-Item -Recurse ./powershell/JIM "$env:USERPROFILE\Documents\PowerShell\Modules\"
Import-Module JIM
```

## Rolling Back a Release

If a release causes issues in production, follow these steps to roll back to the previous version.

### 1. Roll Back Docker Services

Update `.env` to point to the previous version:

```bash
# Change JIM_VERSION to the previous working version
JIM_VERSION=0.3.0
```

Then restart services:

```bash
docker compose -f docker-compose.yml -f docker-compose.production.yml up -d
```

Docker images are immutable; the previous version's images are still available locally (or in GHCR for online environments). This is the fastest rollback path. An upgrade with the installer also keeps the PostgreSQL image the previous release ran, tagged `jim-previous` (`deploy/setup.sh`), so rolling back an air-gapped installation never needs to download it, including on Docker's containerd image store (#2299).

### 2. Restore the Database (If the Release Applied Migrations)

If the release applied migrations, the schema is now ahead of the previous version, and reverting the images alone is not a rollback. Restore the pre-upgrade backup: the database **and** the encryption key set, from the same backup set.

The operative procedure is the customer-facing one; do not duplicate it here:

- [Upgrading -> Rolling back](../docs/administration/upgrading.md#rolling-back)
- [Backup & Disaster Recovery -> Restoring](../docs/administration/backup-recovery.md#restoring)

> **Do not reach for `dotnet ef database update`.** The shipped `jim.web` image is built on the ASP.NET **runtime** base image, which contains neither the .NET SDK nor the `dotnet-ef` tool, so `docker compose exec jim.web dotnet ef ...` fails on any real deployment. Reversing a migration in place is a development-environment operation, not a production rollback path.

**Release-time implication:** because restoring a backup is the only production rollback, a migration that cannot be rolled forward past a bad release is expensive for customers. Review migrations for destructive changes (dropped columns, narrowed types) before releasing, and prefer additive, tolerant schema changes so that a fix-forward release is always possible.

### 3. Roll Back PowerShell Module

```powershell
# From PSGallery (online)
Install-Module JIM -RequiredVersion 0.3.0 -Force

# From air-gapped bundle (offline)
Remove-Item -Recurse "$env:PSModulePath/JIM"
Copy-Item -Recurse ./previous-bundle/powershell/JIM "$env:PSModulePath/"
```

### 4. Clean Up GitHub Release (If Needed)

If you need to retract the release:
- Delete or edit the GitHub Release via the Releases page
- Docker images on GHCR can be deleted via the Packages settings UI
- PSGallery packages cannot be deleted, but you can publish a corrected version

### Prevention

- **Always back up the database *and* the encryption key set** before upgrading JIM, as a matched pair; a database backup without its keys cannot decrypt any stored secret when restored (see [Backup & Disaster Recovery](../docs/administration/backup-recovery.md))
- Deploy to a staging environment first and run smoke tests before promoting to production
- Keep previous Docker images available locally; do not prune images immediately after upgrading

## Troubleshooting

### Release Workflow Fails

1. **Build/test failures**: Check the workflow logs for specific errors
2. **PSGallery publish fails**: Verify `PSGALLERY_API_KEY` secret is set correctly
3. **Docker push fails**: Ensure `GITHUB_TOKEN` has `packages: write` permission
4. **"Pushed image is not the tested image"**: the push build rebuilt a layer instead of reusing the one that was scanned and smoke-tested, so the pushed image is not what was tested. `build-containers` pushes each image by digest and moves the release tags only after this check passes, so no tag points at the rejected image and nothing is signed. The usual cause is the two builds receiving different build arguments (#1792): both must take `steps.build_args.outputs.list`. Re-running the failed jobs will not help: a re-run replays `release.yml` as it stood at the tag. Fix the workflow on `main` and tag the release again on the fixed commit

### Runner Acquisition Timeout

GitHub-hosted runners can occasionally fail to be acquired, causing jobs to time out with:

```
The job was not acquired by Runner of type hosted even after multiple attempts
```

This is a GitHub infrastructure issue, not a code problem. When this happens to the release workflow:

1. **Go to the failed run**: `https://github.com/TetronIO/JIM/actions` and find the Release workflow run
2. **Click "Re-run failed jobs"** (not "Re-run all jobs"): this re-runs only the jobs that failed, skipping any that already succeeded
3. **If the entire workflow failed** (e.g., `validate` timed out and all downstream jobs were skipped), use **"Re-run all jobs"** instead

**Important**: The release workflow is triggered by a tag push (`v*`). Re-running jobs on the existing workflow run is safe and does not require deleting and re-pushing the tag. GitHub retains the workflow run and its tag reference, so re-runs work correctly.

**Workflow job dependency chain:**

```
validate
+-- build-containers (needs: validate)
|   +-- publish-powershell (needs: validate, build-containers)
|   +-- create-bundle (needs: build-containers)
|   +-- create-release (needs: build-containers, publish-powershell, create-bundle)
```

Nothing publishes unless Docker images build successfully; PSGallery publish waits for `build-containers` to prevent partial releases.

- If `validate` fails: all downstream jobs are skipped; re-run all jobs
- If `build-containers` fails: everything downstream is skipped (no partial release); re-run failed jobs
- If `publish-powershell` fails: `create-release` is skipped; re-run failed jobs (PSGallery publish is idempotent; it skips if the version already exists)
- If `create-bundle` fails: `create-release` is skipped; re-run failed jobs
- If `create-release` fails: all artefacts are built, only the GitHub Release needs creating; re-run failed jobs

**Note**: Unrelated workflows (e.g., CodeQL) may also fail due to runner timeouts. These do not affect the release and can be re-run independently.

### Image Load Fails in Air-Gapped Environment

1. Verify the archive wasn't corrupted during transfer, before extracting it, then the files inside it:
   ```bash
   sha256sum -c jim-release-X.Y.Z.tar.gz.sha256
   # after extracting, from inside jim-release-X.Y.Z/
   sha256sum -c checksums.sha256
   ```
   Every bundle up to v0.16.0 shipped a `checksums.sha256` that failed on every line, because each file was listed under the build machine's folders (#1942); the release workflow now runs both checks on the archive as published.

2. Ensure sufficient disk space for Docker images

3. Check Docker is running:
   ```bash
   docker info
   ```

### Version Mismatch

If versions appear inconsistent:

1. Verify `VERSION` file contains the correct version
2. Run a clean build: `dotnet clean && dotnet build`
3. Check the tag matches the VERSION file content

## Security Considerations

1. **Verify checksums**: Always verify SHA256 checksums before deploying in production
2. **Verify signatures**: Use cosign to verify image signatures when possible
3. **Review changes**: Check CHANGELOG.md for security-relevant changes before upgrading
4. **Backup before upgrade**: Always back up the database and the encryption key set together before upgrading JIM; see [Upgrading](../docs/administration/upgrading.md)
