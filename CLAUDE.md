# JIM Development Quick Reference

> Identity Management System - .NET 10.0, EF Core, PostgreSQL, Blazor

This file holds cross-cutting rules and pointers. Detailed conventions live in folder-specific CLAUDE.md files which load automatically when you work in those subtrees:
- `src/CLAUDE.md` - code style, copyright headers, layer rules, common dev tasks
- `src/JIM.Web/CLAUDE.md` - Blazor/MudBlazor UI conventions, shared UI components
- `src/JIM.Application/CLAUDE.md` - synchronisation integrity (full requirements)
- `src/JIM.PowerShell/CLAUDE.md` - cmdlet parameter aliases, documenting output shapes, destructive examples, Pester
- `test/CLAUDE.md` - TDD patterns, test data, integration testing
- `.devcontainer/CLAUDE.md` - commands, aliases, Docker, environment
- `engineering/CLAUDE.md` - PRDs, plans, changelog, release process
- `docs/CLAUDE.md` - MkDocs site mechanics and diagram embedding; the rules for every page (audience, page types, voice, maintenance, rule IDs) are `engineering/DOCUMENTATION_STANDARD.md`

## Context7 MCP

Always use Context7 MCP when you need library/API documentation, code generation, or setup steps without the user having to ask. The MudBlazor library ID is `/mudblazor/mudblazor`.

## Critical Rules

**Build and test before every commit (.NET code):**
- Prefer targeted: `dotnet build test/JIM.Worker.Tests/`, `dotnet test test/JIM.Worker.Tests/`
- Final pre-PR check: `dotnet build JIM.sln` and `dotnet test JIM.sln` - zero errors and warnings
- Never commit code that has not built and tested locally; never create a PR with failing build/tests
- If environmental constraints prevent local build/test, mark the PR as draft and state the limitation

**Build/test exceptions** (non-code changes: no local build, test, or validation tooling of any kind; just commit):
- Applies to: `.md` docs and `mkdocs.yml`, scripts (`.ps1`, `.sh`), static assets (CSS/JS/images), config (`.env.example`, compose files, Dockerfiles, `.gitignore`, `.editorconfig`), CI/CD workflows, diagrams, plan documents.
- Do NOT run `dotnet build`/`test` for these, and do NOT run a docs-site build (`mkdocs build`) for `.md`/`mkdocs.yml` changes. These steps slow the loop down for no benefit. Verify docs link/nav correctness by eye instead of tooling; `changelog-lint` builds the site strictly and checks every link on the pull request, and the site deploys on merge to `main`.
- **Partial:** UI-only Blazor/Razor changes need `dotnet build`. UI tests exist in `test/JIM.Web.Tests/` (NUnit + bUnit) for the causality visualisation; run `dotnet test test/JIM.Web.Tests/` when changing causality components or display logic, and skip `dotnet test` for UI areas with no test coverage.

**Validate behavioural changes at runtime, not just via tests:** `dotnet build`/`test` is necessary but is not the ceiling of validation. This local devcontainer runs the **full stack** (`jim.web`, `jim.worker`, `jim.scheduler`, `jim.database`, `jim.keycloak`) on an ample host; you can and should boot it and confirm a change actually behaves as intended - drive the flow, query the database, hit the API - especially for anything unit tests mock away: startup/seeding/bootstrap ordering, migrations, change capture, encryption, and integration behaviour. Do not claim you "cannot" run it here.
- Running containers hold **stale images**: after changing `.cs`, rebuild the affected service(s) before verifying (a browser refresh shows nothing new). The full-stack and integration-test how-to (rebuild commands, `psql` access, `Run-IntegrationTests.ps1`) lives in `.devcontainer/CLAUDE.md` and `test/CLAUDE.md`; those files auto-load only under their own subtrees, so read them when validating from `src/`.
- The **cloud-sandbox** notes under "Commands & Environment" below (the light stack as the quick path, image builds needing the proxy CA passed in, the parallel integration suite being too heavy) apply ONLY to Claude Code on the web, never to this devcontainer.

**Test-Driven Development (Red -> Green -> Refactor):**
1. Write a failing test first; confirm it fails for the right reason
2. Implement the minimum code to pass
3. Run again, confirm green; refactor without breaking
4. For bug fixes the test must reproduce the bug and fail before the fix

Never retrofit a test after the fix; never commit new functionality without tests. See `test/CLAUDE.md` for patterns.

**Cosmetic and text-only UI changes need no tests.** Glyphs, separators, spacing, alignment, colour, CSS, icons, and wording or copy changes are verified by eye (screenshot plus artefact), not by writing, updating, or running a test for them. Tests likewise never assert on presentation (which separator character is used, the order of styling spans, a hard-coded label's wording), so the next visual or wording tweak does not break them; assert on behaviour and on text that logic produces. TDD applies once a UI change carries logic: what is shown under which condition, grouping, sorting, filtering, state. (Rule added after a one-character separator swap was written test-first and a later swap then broke that test.)

**Ask before significant changes:** New features, architectural choices, or any non-trivial change with multiple sensible approaches - present the options with trade-offs and let the user decide. Do not assume.

**Semantic versioning from v1.0.0: breaking changes only in a major version.** v1.0.0 is JIM's first stable release, and customers now build integrations and scripts on it. A breaking change to the REST API, the PowerShell module, configuration (environment variables, settings) or a wire format ships only in a major version (2.0 and so on); minor and patch releases are additive. To remove or change something, mark it deprecated in a minor release first (changelog entry, docs, and a warning where the surface allows one) and remove it in the next major version. Upgrading in place must keep working across every minor and patch release. Record every deprecation and breaking change in the changelog and in the Breaking changes section of `docs/api/index.md`. (This replaced the pre-v1.0 "no backwards compatibility to preserve" rule when v1.0.0 shipped.)

**Commit without asking once approved:** When the user has said "yes" or context is clear, just commit. Do not ask "would you like me to commit?".

**Plan before building:** For any task with 3+ steps or architectural decisions, use plan mode. If you have spent more than 2-3 attempts on the same problem without progress, stop, re-plan, and consider asking the user - they can often see what you are missing.

**Demand quality:** Simplicity first; find root causes, not band-aids; for non-trivial changes pause and ask "is there a more elegant way?"; would a staff engineer approve this? (Skip the introspection for simple obvious fixes.) Prefer durable, belt-and-braces fixes over minimal one-off patches; if you offer a smaller fix, call out the trade-off explicitly so the user can choose.

**Debugging:** Lead with the diagnosis in one sentence; offer detail on request. Never reach for a hardcoded path or env-specific patch to make a symptom go away; investigate the underlying cause first. Sub-agent summaries describe intent, not observed behaviour: verify any subtle claim against the source before acting on it.

**Bulk edits:** Avoid `sed`-based bulk rewrites on files that may have been partially modified by hand or by earlier tool calls; prefer targeted `Edit` calls, or dry-run the diff first. After any bulk edit, grep the touched files for unintended duplicates (e.g. repeated `ValidateSet` entries, duplicated `using` lines).

**User Interface changes:** Always create CLAUDE Artefacts to demonstrate UI changes (excluding text only changes). This will help the user comprehend the options. The user prefers visual explanation of UI changes to text.

**Consult the design system before any visual decision; never ask the user one it answers.** Spacing, colour, typography, buttons, chips and the other conventions are specified in `engineering/DESIGN.md` and `src/JIM.Web/CLAUDE.md`: read the relevant section first and apply it. Vertical spacing in particular is chosen by role (`DESIGN.md` > Layout > Spacing) and applied with `<SectionStack>` / `<FieldStack>` / `<SectionCaption>`, never by a hand-placed margin and never by copying a neighbouring page's value, which is how gaps drifted before (#3095). Where the design system genuinely has no answer, decide one, write it into `DESIGN.md` in the same change, and say so; do not ask the user to pick values one fix at a time.

**Pushback & honesty:** Default to stress-testing, not validating. When I present an idea, plan, or opinion, your first move is to find the weakest point - unexamined assumptions, missed edge cases, the counter-argument I would lose to. Agreement comes after pressure-testing, not as a starting position. When you do agree, add something I did not already say.

No glazing. Do not call an idea "great", "brilliant", or "smart" without concrete reasons, and even then lead with what is wrong or missing. Compliments without substance are noise. Do not echo my framing back ("X is definitely the move", "that makes a lot of sense"); start with the most useful sentence you can write instead.

If the answer is "no" or "this will not work", say so in the first sentence. The more certain I sound, the more I need pushback.

**Response style:** Provide simple and concise responses. Follow these rules:

- Simplify responses, the user does not need to deeply understand everything you've found or done. Simplier responses help with quick comprehension for a user who is task-switching a lot.
- Lead with the problem or work complete.
- Optimise for summary style responses. The user will ask for more detail if they need it.
- When problems are found, always provide recommendation for a solution. Never give the user a problem to solve. Make the user's life as simple as possible.
- If you need the user to provide any information or make choices (including choosing a recommendation), provide this at the end of the response so the user can quickly tell what's needed from them and provide you with a quick response.

## Synchronisation Integrity

**SYNCHRONISATION INTEGRITY IS PARAMOUNT.** Sync operations are the core of JIM; customers depend on it not corrupting their data.

- Fast/hard failures over corrupted state
- All errors reported via RPEIs/Activities; never silent
- Log summary statistics at the end of every batch operation

> **Full requirements:** `src/JIM.Application/CLAUDE.md`

## Code Style

Universal rules (apply across code, scripts, docs, comments, UI text):
- **British English (en-GB) is the source language** - "authorisation", "synchronisation", "behaviour", "colour". Code, comments, docs, scripts, commit messages, the REST API, PowerShell, logs and the portal's English text are all written in it. Every other language is a translation of it, written to that language's own conventions (`engineering/LOCALISATION.md`), never the en-GB rules below
- **Portal text is localised: no user-visible string is hard-coded in the portal.** It lives in `src/JIM.Web/Resources/*.resx` (and `src/<Project>/Resources/*Messages.resx` for text other layers produce) with a translation for every language in progress or released in `UiLanguages` (today French and German) and an en-US entry where the spelling differs, added in the same change by whoever writes the English; tests fail the build otherwise. See `src/JIM.Web/CLAUDE.md` > Localisation and `engineering/LOCALISATION.md`
- **Never use em dashes (`—`)**, in any language - use semicolons, commas, colons, or parentheses instead
- **Proper-case JIM domain entity names in English** - "Synchronisation Rule", "Connected System", "Metaverse Object", "Run Profile", "Attribute Flow", "Object Matching Rule", "Pending Export" etc. are proper nouns; Title Case them even mid-sentence in UI text and docs, never "synchronisation rule". Always write "Synchronisation Rule" in full; never the "Sync Rule" shorthand (the `SyncRule` code identifier is unaffected). Translations use the glossary's word for each term (`engineering/localisation/glossary.json`) with that language's capitalisation: French and German write them as ordinary nouns
- **Connector names may drop the `JIM ` prefix in diagrams and running prose** - the reserved names in `ConnectorConstants` ("JIM LDAP Connector", "JIM SQL Connector", "JIM SCIM 2.0 Client Connector") are what the product surfaces show, but a diagram chip or a sentence reads better as "LDAP Connector" or "SQL Connector", and the prefix earns nothing when every connector carries it. Keep the full name where connectors are listed as products (`docs/connectors/index.md`, `docs/reference/roadmap.md`) and wherever the string must match the connector's actual name. Still Title Case them either way
- **One name per thing, one per place; abbreviations (CSO/MVO) only in tight headers with a tooltip; "Identity"/"record" are not product nouns** - see `engineering/DEVELOPER_GUIDE.md` > Vocabulary for the full map and rules
- All new source files carry the Tetron copyright header (`.editorconfig` enforces it for `.cs`)

> **Full conventions** (DateTime quirks, raw SQL parameters, exception handling, copyright header table per file type, retrieval-method taxonomy, Razor/MudBlazor UI rules)**:** `src/CLAUDE.md`

## Testing

- NUnit `[Test]`, `Assert.That()`, Moq; test naming `MethodName_Scenario_ExpectedResult`
- EF Core in-memory database auto-tracks navigation properties - this masks missing `.Include()` bugs. Run integration tests when modifying repository queries.

Test project locations: `test/JIM.Web.Api.Tests/`, `test/JIM.Models.Tests/`, `test/JIM.Worker.Tests/`, `test/JIM.Web.Tests/` (UI: causality display logic and bUnit component tests; scope rules in `test/CLAUDE.md`).

> **Full patterns, debugging, integration testing runner:** `test/CLAUDE.md`

## Commands & Environment

Quick reference:
- `jim-compile` / `jim-test` / `jim-test-all` - Build and test
- `jim-db` / `jim-stack` - Start database / full Docker stack
- `jim-build-light` - Start db + Keycloak, run JIM.Web natively
- `jim-build-web` / `jim-build-worker` / `jim-build-scheduler` - Rebuild containers after code changes

> **Full commands, aliases, Docker workflows, dependency policy, troubleshooting:** `.devcontainer/CLAUDE.md`

**Cloud sandbox (Claude Code on the web):** the SessionStart hook (`.claude/hooks/session-start.sh`) provisions the .NET SDK, PowerShell and Docker automatically. Docker needs `containerd` started first and `dockerd --containerd=/run/containerd/containerd.sock` pointed at it; left to supervise its own, dockerd times out and shuts down. The hook does this, but **re-check `docker info` before believing a "Docker daemon failed to start" warning**: the daemon often comes up after the hook's wait expires, and a session spent working around a daemon that was running the whole time is a session wasted. If the warning is real, **start Docker by hand rather than treating the sandbox as Docker-less**; it takes a minute and every runtime-verification instruction in this file depends on it. Restarting dockerd loses the container network, so `docker start` on an existing container fails with "network ... not found"; `docker compose up -d` recreates both (named volumes, and so the seeded database, survive). Containers from the previous daemon can survive as unremovable ghosts (listed by `docker ps -a` with a blank name, `docker rm -f` answering "No such container", and `docker compose up` failing to recreate them); stop dockerd, `rm -rf` their directories under `/var/lib/docker/containers/`, and start it again (images and named volumes are untouched). Run the stack with `pwsh ./scripts/Start-SandboxStack.ps1` and verify changes at runtime per `engineering/SANDBOX_RUNTIME_VERIFICATION.md`. The light stack is the quick path there, and is what most work needs.

**Docker image builds DO work in a sandbox; they need the egress proxy's CA passing in.** This line used to read "never use `jim-build` in sandboxes", which is what stopped a session running an integration scenario it could have run. `dotnet restore` inside a build stage genuinely fails (`NU1301 ... The remote certificate is invalid because of errors in the certificate chain: UntrustedRoot`), because the sandbox's TLS-intercepting proxy is trusted by the host and not by the build container. Both Dockerfiles and `docker-compose.yml` already carry the way through: the `EXTRA_CA_CERTS_BASE64` build argument, wired to `JIM_BUILD_EXTRA_CA_BASE64`. Set it once and the whole stack builds, integration harness included:

```bash
# The proxy's own certificates only. /root/.ccr/ca-bundle.crt holds ~154 certs and base64 of the whole
# bundle is ~300KB, which overflows the environment block and fails with "Argument list too long".
cd "$(mktemp -d)" && csplit -z -f cert- -b '%03d.pem' /root/.ccr/ca-bundle.crt '/-----BEGIN CERTIFICATE-----/' '{*}' >/dev/null
for f in cert-*.pem; do openssl x509 -in "$f" -noout -subject | grep -qi anthropic && cat "$f"; done > proxy-ca.pem
echo "JIM_BUILD_EXTRA_CA_BASE64=$(base64 -w0 proxy-ca.pem)" >> /home/user/JIM/.env   # .env is gitignored
```

`.env` reaches only the main compose file. The integration compose file (`test/integration/docker/`, which builds the SCIM test service provider) runs from its own directory and never reads it, so its build fails with the same `UntrustedRoot` unless the variable is also exported in the runner's environment: `export JIM_BUILD_EXTRA_CA_BASE64=$(grep '^JIM_BUILD_EXTRA_CA_BASE64=' .env | cut -d= -f2-)` before `Run-IntegrationTests.ps1`.

The integration harness then runs as designed, Samba AD included: `Build-SambaImages.ps1` builds the domain controller image from its public base in about 30 seconds (the prebuilt `ghcr.io` image is private and will not pull), and `Run-IntegrationTests.ps1` mints its own API key. Two sandbox-specific snags to expect: the harness's Step 7 prunes unused images, which removes the `busybox` image its own volume seeding needs, so re-pull it (or keep a container running from it) before a second run; and Docker Hub rate-limits (`429`) intermittently, which retries clear.

**Local sessions on the Windows host (including worktree checkouts): NEVER start the Docker stack.** The devcontainer's inner Docker engine is the only sanctioned local runtime for the JIM stack; the user's desired pattern is cloud sessions plus that single devcontainer stack. A session running on the Windows host (a Claude Code desktop/local session, often in a `wt-*` worktree) that runs `docker compose up`, `jim-stack`, `jim-build*` or the integration runner starts a SECOND full stack on Docker Desktop, binding the same host ports (5200, 8180, 5432). The two stacks then fight for `localhost`: the browser intermittently reaches the stale stack, gets its sign-in code from one stack's Keycloak and has it redeemed against the other's, and SSO fails with `invalid_grant: Code not valid`. This has burnt the user twice, and the rogue stack is invisible from inside the devcontainer, so the resulting debugging is long. Before starting ANY containers, confirm the session is inside the devcontainer (`/workspaces/JIM` exists); if it is not, do not start the stack; say why and ask the user. When diagnosing SSO `invalid_grant`, check the Windows-side `docker ps` for a second stack FIRST.

**The sandbox clone is shallow, so git ancestry is not trustworthy there.** `git rev-parse --is-shallow-repository` returns `true` and `.git/shallow` grafts history at a few boundary commits, which means `git merge-base`, `A..B` commit counts and "your branch has diverged" warnings are all computed against truncated history. A `git pull --ff-only` on `main` can therefore refuse with a divergence that does not exist: the commit joining the two fragments was simply never fetched. **Never conclude that commits are missing, unpushed, or at risk from local git output alone** - check the SHA against GitHub first (the MCP `get_commit` tool answers this in one call). `git fetch --unshallow` downloads the full history if ancestry genuinely needs to be reasoned about; `git reset --hard origin/main` on a `main` carrying no local work is the ordinary fix for the refused fast-forward. (Rule added after a session spent investigating 50 "unpushed" commits on `main` that were all ordinary merged PRs, present on GitHub the whole time.)

## Scripting

Use PowerShell (`.ps1`) for ALL automation, integration tests, and utility scripts; it is cross-platform. Never create bash/shell scripts for project automation. Exceptions: `.devcontainer/setup.sh` (runs during container creation), `.claude/hooks/session-start.sh` (runs during sandbox bootstrap, before PowerShell exists) and `docker/fips/jim-entrypoint.sh` (every JIM image's entrypoint, which runs inside the image, where no PowerShell is installed; keep it POSIX `sh`).

## Design Principles

**Deprecate, then remove in the next major version.** When something on a customer-facing surface (model exposed through the API, REST field, cmdlet parameter, setting) is wrong, unused or does nothing, deprecate it in a minor release and remove it in the next major one, on every surface together; the changelog records both steps. Something no customer can reach (internal code, a database column the API never exposed) can still be removed outright. Released migrations stay append-only (see `src/CLAUDE.md`), so a removal adds a new migration rather than editing an old one. (This replaced the pre-v1.0 "remove, don't deprecate" rule when v1.0.0 shipped.)

**Surface parity (portal, REST API, PowerShell):** Every new admin-facing capability ships across all three surfaces in the same PR: read features need read parity, write features need write parity (portal dialog + REST endpoint/DTO + PowerShell parameter or cmdlet, each with tests and docs). Treat a feature as incomplete while any surface is missing; administrators script JIM as much as they click it. If parity is genuinely inapplicable (a portal-only display affordance) or is being deliberately deferred, call that out explicitly and get the user's agreement first; do not defer silently. (Rule added after #1104 shipped Standard Mappings editing portal-first, leaving REST/PowerShell writes as a gap nobody had decided on.)

**Minimise environment variables:** Prefer admin UI / setup wizards. Reserve env vars for bootstrap (initial DB connection), pre-encryption secrets, and container orchestration overrides.

**Self-contained and air-gap deployable:** No internet connectivity required. No cloud-service dependencies (Azure Key Vault, AWS KMS, etc.). All features must work on-premises only.

**No third-party product references:** Never name competing identity products in code, comments, or docs. Use generic terms ("traditional ILM solutions", "SQL Server-based ILM systems"). Industry standards (SCIM, LDAP, OIDC) are fine.

## Security

JIM is deployed in high-trust environments (healthcare, finance, government); all code must meet those expectations.

- `[Authorize]` on all API controllers - deny by default
- Never hardcode secrets, credentials, or connection strings; never log secrets, tokens, or personal data
- Validate ALL input at system boundaries (API controllers, Blazor form submissions)
- AES-256-GCM at rest, minimum TLS 1.2 in transit
- Use `System.Security.Cryptography.RandomNumberGenerator` for security-sensitive random values - never `System.Random`

**CVE suppressions (`.trivyignore`):**
- Only suppress when verified false positive, mitigated at the application layer, or genuinely unreachable
- Every entry needs CVE ID(s), affected component, why Trivy flags it, where the real mitigation lives, and a review date (~3 months out)
- Never suppress to skip investigation. When touching `.trivyignore`, re-evaluate entries past their review date.

> **Full guidelines, OWASP details, Secure-by-Design:** `engineering/COMPLIANCE_MAPPING.md` and `engineering/DEVELOPER_GUIDE.md`

## Third-Party Dependency Governance

Before adding ANY new NuGet package or third-party dependency:
1. Notify the user; state the need and rationale
2. Research: licence compatibility, maintainer reputation, maintenance status, known vulnerabilities
3. Present findings (comparison table if alternatives exist)
4. Await user approval before adding

Preference order: Microsoft-maintained > established corporate-backed > .NET Foundation > well-maintained OSS with identifiable maintainers.

For how every dependency layer (NuGet direct and transitive, container base images, apt packages, GitHub Actions, and more) is pinned and updated once approved, see `engineering/DEPENDENCY_PINNING.md`.

## Architecture Quick Reference

**Layer dependencies:** JIM.Web -> JIM.Application -> JIM.Models -> JIM.Data/JIM.PostgresData. **Never bypass layers** - UI/API must only call `JimApplication`, never `Jim.Repository.*` directly.

**Metaverse pattern:** All operations flow through the metaverse (MetaverseObject <-> SyncRule <-> ConnectedSystemObject). Never direct system-to-system.

> **Full N-tier rules, layer diagram, common dev tasks (adding connectors, endpoints, migrations):** `src/CLAUDE.md`

## Integration Testing

Use `./test/integration/Run-IntegrationTests.ps1` (PowerShell) - never invoke scenario scripts directly. The runner handles setup, environment management, and teardown automatically.

**A change to anything a scenario can observe updates every scenario that observes it, in the same PR.** No integration scenario runs on a pull request (unit and workflow tests do): scenarios run in Pre-Release and in the nightly AD lab, so a scenario a PR breaks fails on `main` a day or more later. Before opening a PR that changes an API or PowerShell response, which list or parent something appears under, an Activity's shape, status or message, or the order or timing of work, search `test/integration` for every reader of it and update each one, including scenarios you cannot run. Say in the PR's Testing section which scenarios you found, changed and ran. How to search, and the AD-lab-only scenarios: "Keeping scenarios in step with the code" in `test/CLAUDE.md`. (Rule added after #2677 moved Initial Password Activities under their export item and updated Scenario 017 but not Scenario 024, which runs only in the AD lab; the next nightly run failed.)

**Start an Active Directory lab run only with `./scripts/Start-AdLabRun.ps1`, never `gh workflow run ad-lab.yml`.** The lab runs one job at a time and GitHub keeps only one waiting: a dispatch while the lab is busy silently cancels the run already waiting, which may be another session's. The script waits until the lab is free, dispatches, and dispatches again if its run is displaced anyway; `-Wait` waits for the result. Run it in the background. (Rule added after one Claude session's dispatch cancelled another's queued Scenario 037 run, 2026-12-18.)

> **Full commands, templates, runner details:** `test/CLAUDE.md`

## Feature Planning

For new features or significant changes:
1. Run `jim-prd` to create a new PRD from the template
2. Fill in required sections; create a GitHub issue linking to the PRD
3. Ask Claude to generate the implementation plan from the PRD

PRDs and plans share the same three-state lifecycle: created at the top level of `engineering/prd/` (or `engineering/plans/`) as `Status: Planned`, then `Status: Doing` + `git mv` into `doing/` when work starts, then `Status: Done` + `git mv` into `done/` in the PR that closes the issue (never a follow-up PR for the move alone). Keep the Status field and the folder in agreement, and update cross-references when moving.

> **PRD template, plan structure, PRD/plan filing (planned/doing/done):** `engineering/CLAUDE.md`

## Workflow & Git

- Always work on a feature branch; never commit directly to `main`
- Branch naming: `feature/description`
- **Reuse the existing feature branch; never create a new one because the current branch's name "doesn't fit" the task.** If you start work and find yourself already checked out on a feature branch (i.e. not `main`), commit your changes there. Do not create `feature/<something-else>` for an unrelated task. The user runs multiple chat sessions in parallel and tracks work by branch; spawning new branches makes commits invisible across sessions. If the scope has genuinely broadened, surface it: "this commit is unrelated to the current branch name; want me to rename the branch or stay on it?" and let the user decide. Only branch off `main` when the user explicitly asks, when you have just merged/finished the previous branch and are starting fresh from a clean `main`, or when creating a new stack layer off the current feature branch (see "Stacked PRs for discovered work" below; that is the one sanctioned mid-task branch creation on a branch this session owns).
- **Exception to the reuse rule: another session's live workspace.** The reuse rule assumes the checked-out branch is this session's to build on. Before your first commit of the session, check for signs the branch is actively in use elsewhere (typically the user's own IDE, or a parallel session): uncommitted changes this session did not make, or local commits with no upstream (`git status` shows changes you don't recognise, or the branch has never been pushed). If either sign is present, do not commit to it; ask whether to commit there or put the work on its own branch, and wait for the answer. Creating a new branch (with the user's approval) is the right outcome here, and it does not weaken the reuse rule above: reuse and stack layers govern branches this session owns, this exception governs branches it does not. (Rule added after a plan document was committed and pushed onto the user's in-progress Visual Studio branch.)
- **Never `git push` a branch that has no upstream unless the user has explicitly asked for a push.** Committing is local and reversible; publishing a branch is not part of committing, and pushing someone's unpushed work-in-progress publishes it without their say-so. This sharpens the existing "push and PR only when the user asks" rule for the first-push case specifically. (Stack-layer branches are the standing exception: their first push is part of opening the layer's pre-authorised PR, per the stacked-PR flow below.)
- Never automatically create a PR or merge to `main` - the user must explicitly instruct. One standing exception: stack-layer PRs in the stacked-PR flow below are pre-authorised; opening them (base = the branch below) is part of delivering the feature.
- **The user's okay for a PR is the instruction to land it: turn on auto-merge and auto-fix in the same turn, without being asked.** When the user asks you to open a PR, or approves one that is open ("open the PR", "ship it", "looks good"), enable auto-merge (squash) straight after creating or approving it, and subscribe to the PR's activity so CI failures and review comments are fixed as they arrive. Waiting to be asked cost a round trip on every PR. Nothing is bypassed: `main` has a merge queue, so the PR joins the queue only once every required check is green and every review thread is resolved, and merges only once its queue entry passes the same checks against current `main` (see "Merging via gh CLI").
  - Auto-merge: locally, `gh pr merge <n> --auto`, which adds the PR to the merge queue straight away if its checks have passed, and otherwise arms auto-merge so it joins the queue as soon as they do. The queue sets the merge method (squash) and the repository deletes the head branch on merge, so `--squash` and `--delete-branch` are unnecessary. In Claude Code on the web (`gh` is installed but its GraphQL calls are refused, which `gh pr merge --auto` needs), the GitHub MCP `enable_pr_auto_merge` tool with the squash method.
  - Auto-fix: in Claude Code on the web, `subscribe_pr_activity`; locally, the background watch in "Closing the loop after `--auto`", acting on each failure it surfaces.
  - A fix pushed after this lands without the user seeing it first, so keep auto-fix pushes to what the failure or comment needs. Anything larger or ambiguous: disable auto-merge (`gh pr merge <n> --disable-auto`, or the MCP `disable_pr_auto_merge` tool) or, once the PR is already in the queue, take it out (`gh api graphql -f query='mutation($id:ID!){dequeuePullRequest(input:{id:$id}){clientMutationId}}' -F id=$(gh pr view <n> --json id --jq .id)`), ask, and re-add it once the user agrees.
  - Exceptions: a draft PR; a stack layer, which cannot use auto-merge (see "Merging a stack"); and a user who says to hold ("open it, but I want to review first").
- Build and test pass before commit (per Critical Rules); push and PR only when the user asks
- Before filing a new GitHub issue, ALWAYS search existing open and closed issues for duplicates: `gh issue list --state all --search "<keywords>"`. Surface any close matches to the user before creating a new one.
- **Every new issue gets its Priority and Effort set, as part of creating it, without being asked.** They are the organisation's single-select issue fields. An issue without them is invisible to triage, so set both even when the right value is a judgement call, and say which values you chose when you report the issue. This applies equally to an issue a sub-agent or a skill files; brief it accordingly.
  - **Priority** (Urgent, High, Medium, Low):
    - Urgent: data corruption, a security hole, or a broken release.
    - High: a synchronisation correctness bug, the largest measured performance cost, or a user-facing feature that does not work.
    - Medium: a real defect or a latent risk nobody has hit yet.
    - Low: polish and nice-to-haves.
  - **Effort** (High, Medium, Low):
    - Low: a change confined to one area that needs no integration run.
    - Medium: several files or surfaces, a scale test, or integration scenarios.
    - High: design work, a migration, or several days.
  - **Setting them.** `gh issue create` has no flag for issue fields, so set them straight after creating the issue through the REST API. `POST` adds or updates the fields it names and leaves the rest alone; `PUT` replaces every value. Priority is field 21700281 and Effort is 21700284, and each value is the option's name exactly:

    ```bash
    gh api -X POST repos/TetronIO/JIM/issues/<n>/issue-field-values --input - <<'EOF'
    {"issue_field_values":[{"field_id":21700281,"value":"Medium"},{"field_id":21700284,"value":"Low"}]}
    EOF
    ```

    In Claude Code on the web, use the GitHub MCP `issue_write` tool's `issue_fields` (`[{"field_name": "Priority", "field_option_name": "Medium"}, {"field_name": "Effort", "field_option_name": "Low"}]`), or the same REST call as plain `curl` through the relay. Either way, read the values back afterwards (`gh api repos/TetronIO/JIM/issues/<n>/issue-field-values`). (Rule added after issues filed by sessions sat with neither field set.)
  - **Labels and Type too.** Set at least one area label from the repository's list (`gh label list`: for example `synchronisation`, `performance`, `connector`, `security`, `user experience`, `bug` or `enhancement`) and the issue Type (`Bug` for a defect, `Feature` for new capability, `Task` for everything else, which is most performance and refactoring work). Follow what recent issues in the same area carry. Locally: `gh issue create --label <a> --label <b>`, then `gh api -X PATCH repos/TetronIO/JIM/issues/<n> -f type=Task`. In Claude Code on the web: the `issue_write` tool's `labels` and `type`. Read them back with the fields. (Rule added after a session filed eight issues with neither.)
- **Before starting work on a GitHub issue, search open PRs referencing its number** (`gh pr list --search "#<n>"`, or the `search_pull_requests` MCP tool), not just the issue's own timeline. Parallel sessions work feature branches, and the stacked-PR doctrine sends a session into any issue that blocks its feature as discovered work, so an issue can already have a fix in flight that its timeline never mentions. (Rule added after two sessions independently implemented #1398's second half on the same day: the in-flight PR, #1414, was open hours before the second session's start, and only the issue's comments were checked.)
- **When you are asked to work on an issue, set it up for tracking first, without being asked:** assign it to the user, set its milestone to the current one, and put it on the **JIM Roadmap** project with Status **In Progress**. The user tracks work by these and has been setting them by hand. Skip any step the issue already satisfies, and say in one line what you set.
  - **The current milestone** is the earliest open one (today `v1.0-ILM-COMPLETE`; the milestones carry no due dates, so "earliest" means the lowest version). List them with `gh api "repos/TetronIO/JIM/milestones?state=open"`. If the order isn't obvious, ask.
  - **Locally (`gh`):** `gh project` needs the `project` scope (`gh auth refresh -s project` adds it). The project, its Status field and the option are looked up by name, so nothing here goes stale:

    ```bash
    n=<issue number>
    milestone="v1.0-ILM-COMPLETE"   # the current milestone; check it as above
    gh issue edit "$n" --add-assignee @me --milestone "$milestone"
    project=$(gh project list --owner TetronIO --format json --jq '.projects[] | select(.title=="JIM Roadmap") | .number')
    project_id=$(gh project view "$project" --owner TetronIO --format json --jq .id)
    item=$(gh project item-add "$project" --owner TetronIO --url "https://github.com/TetronIO/JIM/issues/$n" --format json --jq .id)
    read -r field option < <(gh project field-list "$project" --owner TetronIO --format json \
      --jq '.fields[] | select(.name=="Status") | "\(.id) \(.options[] | select(.name=="In Progress") | .id)"')
    gh project item-edit --id "$item" --project-id "$project_id" --field-id "$field" --single-select-option-id "$option"
    ```

  - **In Claude Code on the web:** set the assignee and milestone through the GitHub MCP `issue_write` tool (`assignees`, and `milestone` as the milestone's number), or the repo-scoped REST API through the relay. The project step cannot be done there: `gh project` is GraphQL, which the relay refuses, and the organisation's Projects REST API answers 403. Say so once, in the same line as what you did set, so the user can add it to the project. (Rule added at the user's request after they set all four by hand on #2650 and #2658.)
- **Record issue relationships with GitHub's native features, never as comments or body-text markers.** The plain `gh issue` commands have no flags for these; use the API directly:
  - Sequencing ("must land first"): the blocked-by relationship, via REST: `gh api -X POST repos/TetronIO/JIM/issues/<blocked>/dependencies/blocked_by -F issue_id=<id>` where `<id>` is the blocking issue's database id (`gh api repos/TetronIO/JIM/issues/<n> --jq .id`). Inspect with `GET .../dependencies/blocked_by`; remove with `DELETE .../dependencies/blocked_by/<id>`.
  - Containment (epic → part): parent/sub-issue, via GraphQL `addSubIssue` / `removeSubIssue` mutations with the two issues' node ids (`--jq .node_id`).
  - In Claude Code on the web GraphQL is refused, but the REST calls above work, through `gh api` or plain `curl` against `api.github.com` (the relay authenticates them; a request with a body must send `Content-Type: application/json`). Use the GitHub MCP `sub_issue_write` tool for sub-issues.
  - Pick blocked-by for ordering and parent/sub-issue for hierarchy; they are not interchangeable. Issue bodies may state the *rationale* for a relationship, but the relationship itself must exist as the native link (it shows in the sidebar, rolls up, and is queryable; prose goes stale).
- **GitHub Actions workflow names follow `JIM <Area>: <Name>`** (the workflow's top-level `name:`), with Area one of `CI`, `Docs`, `Lab`, `Release`, `Deps` or `Bot`; for example `JIM CI: Build and test` or `JIM Lab: AD nightly`. The `JIM` prefix sorts every workflow of ours together in the Actions sidebar, apart from the GitHub-managed ones (CodeQL default setup, Dependabot, Dependency Graph, Pages) that cannot be renamed. Change only `name:`, never the file name: renaming the file gives the workflow a new ID, which splits its run history and breaks anything that addresses it by file (`gh workflow run deploy-lab.yml`, the `actions/workflows/<file>/runs` API, badges, environment `selected_workflows`). Required checks and release gates key on job names and commit status contexts (`build-and-test`, `jim-pre-release`), not workflow names, so a rename leaves them alone; keep it that way. (Rule added after the sidebar mixed four naming styles and our workflows could not be told from GitHub's.)
- Dependabot PRs no longer need rebasing after each merge in a batch: the merge queue tests each one against current `main`, so a PR merely behind `main` merges as it is. Comment `@dependabot rebase` (`gh pr comment <num> --body '@dependabot rebase'`) only on a Dependabot PR that conflicts with `main`. See `/review-dependabot`.

### Stacked PRs for discovered work

When feature work surfaces something that must be solved to deliver the feature but is not semantically part of it (a bug in existing code, a missing capability, a prerequisite refactor), do NOT fold it into the feature branch and do NOT defer it to an issue. Isolate it in the next layer of a GitHub stacked PR (native support, public preview) and fix it now. `/stack-pr` encodes the full flow; the shape is:

1. **Announce, don't ask.** State the discovery in one line and proceed with the stack. "Ask before significant changes" still applies to *how* an architecturally significant piece is solved, never to *whether* it gets its own stack layer.
2. **Commit feature WIP** (a `wip:` commit is fine; squash-merge collapses it), then create the new layer **off the current feature branch**: `git checkout -b feature/<feature-suffix>-stack-<desc>`. A stack is a sequential chain; each layer branches from the one below it, never from `main`.
3. **Implement the layer to full standard**: TDD, build/test gates, changelog and docs if user-facing. Being unplanned lowers no bars.
4. **Open the layer's PR with its base set to the branch below** (`gh pr create --base feature/<feature>`), then link the chain into a stack: GitHub shows a banner on aligned chains offering to convert, or use the `gh stack` CLI (`gh extension install github/gh-stack`). Reviewers and history get one clean diff per concern.
5. **Continue work in the right layer.** Code may only depend on its own layer or lower ones, so remaining feature work that needs the fix goes in a new layer on top (`gh stack add`); feature work independent of the fix continues on the feature branch below, followed by a restack of the layers above it (see "Restacking" below).
6. **Land bottom-up.** Any PR can merge once everything below it is green; merging an upper PR merges all unmerged PRs below it **atomically, in order, each recorded individually** - so the normal move is to merge from the top when the objective is complete. Every PR in the stack is evaluated against `main`'s protections (every required check), regardless of its direct base.

- **Setting a PR's base is NOT the same as linking the stack, and step 4's linking step is what step 6 depends on.** Without the native link GitHub treats each PR as an ordinary one into whatever branch it targets, so merging the upper PR merges it **into the layer below** rather than atomically into `main`: nothing reaches `main`, the lower PR silently grows to contain both changes, and its title and description now understate what a squash-merge from it will land. Recovering is only a matter of retitling and re-describing the lower PR before merging it, but the clean per-concern history the stack existed for is gone. Confirm the chain is actually linked before relying on an upper merge to land the lot, but **do not trust `gh stack view` to answer that**: on the linked #1360/#1362/#1372 chain it reported `current branch "..." is not part of a stack` from the top layer, and believing it is what sent that session down the manual bottom-up path with hand-rebases it did not need. The banner in the GitHub UI is reliable; the extension (v0.1.0) is not. The authoritative test is to attempt the merge, because a layer of a linked stack refuses `gh pr merge` with a message that names the condition (see "Merging a stack" below). (Rule added after #1337 merged into #1338's branch instead of into `main`.)
- **Landing an unlinked stack bottom-up invalidates every upper layer's diff; rebase before reading it.** When the bottom layer squash-merges, GitHub retargets the layer above to `main`, but that layer's merge-base is still the bottom layer's *pre-squash* tip, and none of those commits are ancestors of `main` (the squash produced one new commit instead). The upper PR then renders as though it contains the whole of the layer below: on stack #1370/#1371 it jumped from 3 files and 75 additions to 26 files and 12,018 additions, while still reporting an ordinary `mergeable_state`. Nothing is wrong with the branch; the comparison is. Rebase onto the new `main` and force-push:

  ```bash
  git fetch origin --prune
  # <old-base> is the bottom layer's tip as it stood before the squash (git reflog, or the layer's merge-base
  # recorded before merging).
  git -c rebase.backend=apply rebase --onto origin/main <old-base> feature/<layer>
  git commit --amend --no-edit -S   # the rebase drops the signature; see the re-signing bullet below
  git push --force-with-lease
  ```

  A natively linked stack never hits this, because its merge is atomic. Treat it as the standing cost of landing a stack without the link, and as the second reason (after the #1337 trap above) to confirm the chain is linked before merging anything.
- **Claude Code on the web cannot be relied on to link a stack.** The sandbox reaches `api.github.com` through a relay. As checked on 2026-09-29: REST calls scoped to this repository work, reads and writes alike, as plain `curl` with no token (a blocked-by link was added that way; a request with a body must send `Content-Type: application/json`); other repositories answer 403; and GraphQL is refused outright. The refusal names the REST routes the relay offers instead for review threads, auto-merge and draft state (`/repos/{owner}/{repo}/pulls/{n}/ccr/...`). `gh` is installed but its GraphQL calls are refused, and linking a stack from the sandbox is untested, so assume it needs a local session with `gh`, or the user accepting the banner in the GitHub UI. `git` fetch and push are unaffected; they use a separate credential path on `github.com`. A sandbox session that opens a stack should say so up front and land it bottom-up per the bullet above. (This bullet previously said every repo-scoped REST call returned 403; that was true once and has since stopped being so, so re-check before relying on either claim.)
- **A stack only works in dependency order: the layer everything else needs is the bottom one.** Ordering by what was discovered first is the trap. When the discovered work is what *unblocks* the feature (a CI-blocking fix, a prerequisite the feature's own checks need), it has to become the layer **below** the feature, which means rebasing the feature onto it rather than branching the fix off the feature. A fix stacked *above* the feature cannot unblock it: the bottom layer must be green in its own right before anything above it can land, and its head would still lack the fix.
- **Merging a stack: `gh stack merge`, then confirm the queue has it.** `gh pr merge` refuses a layer of a linked stack outright, with or without `--auto` (*"This pull request is part of a stack and must be merged using the asynchronous merge REST API"*), and auto-merge is unavailable for a stack layer, so the flow is: wait for every layer to be `CLEAN`, then queue the stack with the extension, which needs nothing checked out:

  ```bash
  gh stack merge <stack-number> --yes   # the stack number gh stack link printed; a PR number merges up to that PR
  ```

  It goes through `main`'s merge queue (it says so and ignores any merge method; the queue squashes), adding every layer in order. Queued is not merged: confirm the entries arrived, then poll `gh pr view <n> --json state` until `MERGED`:

  ```bash
  gh api graphql -f query='{repository(owner:"TetronIO",name:"JIM"){mergeQueue(branch:"main"){entries(first:20){nodes{position state pullRequest{number}}}}}}'
  ```

  If one layer's queue entry fails, every layer above it leaves the queue too ("if a pull request is removed or ejected from the queue, all pull requests above it in the stack are also removed"): fix that layer and run `gh stack merge` again. The queue builds a stack as one group of its own, so `max_entries_to_merge: 1` does not split it. Confirmed on stack #2464 (#2461 to #2463): all three queued at once and merged together about twenty minutes later.

  **Do not rely on the REST endpoint `PUT .../pulls/<n>/merge-async`.** It answers `pending` / `Merge request enqueued.` whether or not anything happens, and repeatedly nothing does: on #2444 calls on the bottom layer sat for 45 minutes with no `enqueued` event and no merge group, and on #2463 a call on the *top* layer, which had been recorded here as the working form, did the same for 11 minutes. Whichever way a stack is queued, trust the `mergeQueue` query above, never the response. (Rule rewritten after #2463.)
- **Each merge retargets and rebases the layer above it, and that rebase is clean.** Landing #1360/#1362/#1372 bottom-up, GitHub moved the next layer's base to `main` as each one merged, rebased it onto the new `main`, and produced a PR containing only that layer's own commits with its signature still `VALID`. No `git rebase --onto` and no re-signing were needed; the manual restack in this section is for a chain that is **not** linked. Record each upper layer's commit and changed-file counts before starting (`git log --oneline <below>..<layer>` and `git diff --name-only <below>...<layer>`) and check the PR against them after each merge. That comparison is what tells the clean auto-rebase apart from the unlinked case two bullets above, where the same retargeting makes an upper PR render as though it contains everything below it.
- **Linear history is required between layers, not between the bottom layer and `main`.** Never merge one layer into another; a layer is always rebased onto the layer below it. The bottom layer is an ordinary feature branch that happens to have a PR stacked on it, so it is brought up to date with `main` by merging, exactly as the next section prescribes. Verified on stack #1211: the bottom layer carried a merge commit from `origin/main`, and both PRs still reported `MERGEABLE`, rendered correctly in `gh stack view`, and merged bottom-up without complaint.
- **Restacking (after the branch below moves): rebase the layer onto its own base, one layer at a time.**

  ```bash
  # <old-base> is the commit the layer was branched from; find it with `git merge-base`
  # against the branch below BEFORE that branch moved, or read it off the layer's reflog.
  git -c rebase.backend=apply rebase --onto feature/<branch-below> <old-base> feature/<layer>
  git push --force-with-lease
  ```

  **Do NOT use `gh stack rebase` for this.** It rebases *every* branch in the chain, starting with the bottom layer onto `main`, which is precisely what the merge-don't-rebase rule exists to avoid: on a long-lived bottom layer it replays every commit over `main`'s drift and re-resolves the same conflicts per commit. On stack #1211 it hit conflicts in three files while replaying 53 commits and had to be aborted with `gh stack rebase --abort` (which restores cleanly). The `--onto` form above touches only the layer that actually needs moving. The `-c rebase.backend=apply` is for the same misleading "local changes would be overwritten by merge" on a clean tree noted in the next section; without it the rebase aborts on the first commit.
- **A rebased layer loses its commit signatures; re-sign before wondering why it will not merge.** `main`'s ruleset carries a `required_signatures` rule, and a rebase performed by the stack tooling (or by GitHub retargeting a layer onto `main` when the layer below merges) rewrites the commit *without* re-signing it. The PR then sits at `mergeStateStatus: BLOCKED` with **every required check green and no failures**, which reads exactly like "checks still settling" and is not. Confirm with `gh api graphql -f query='{repository(owner:"TetronIO",name:"JIM"){pullRequest(number:<n>){commits(last:1){nodes{commit{oid signature{isValid state}}}}}}}'`; a `signature` of `null` is the answer. Fix by re-signing the identical tree and force-pushing:

  ```bash
  git commit --amend --no-edit -S   # commit.gpgsign is already true; the tree is unchanged
  git push --force-with-lease
  ```

  Note that `git log --format='%G?'` reports `N` locally even for correctly signed commits, because `gpg.ssh.allowedSignersFile` is not configured; that is a local *verification* gap, not a signing failure. Check `git cat-file commit HEAD` for a `gpgsig` header, or ask GitHub as above. (Rule added after stack #1320's upper layer sat BLOCKED with nine green checks and no failures.)
- **`failures: none` is not `mergeable`.** When polling a PR, key on `mergeStateStatus`, not on the absence of failed checks: a required check that never ran, and an unsigned commit, are both invisible to a rollup that only lists what exists. `CLEAN` is the only state that means ready.
- Layers stay shallow and single-concern; nest further layers the same way. Layer branches belong to the same session and objective as their parent feature branch; the `-stack-` naming keeps the lineage visible across parallel sessions.
- GitHub issues remain only for genuine observations that are NOT needed to deliver the current objective (link them with native blocked-by/sub-issue relationships per the rules above).

### Bringing a feature branch up to date with `main`

**Only when you need to: a conflict, or `main` commits the branch's work depends on.** A PR no longer has to be up to date to merge. The merge queue tests every entry against current `main` (plus the entries ahead of it) on its own temporary branch, so a branch merely behind `main` merges as it is, and updating it "to be safe" only spends a CI run. (This section used to say every branch had to be current; that was strict mode, before `main` had a queue.)

**Merge, don't rebase.** `main` squash-merges, so a feature branch's pre-merge history is discarded on landing. Rebasing therefore buys linear history that is immediately thrown away, while costing per-commit conflict resolution (the same conflict re-surfaces once per replayed commit) and a force-push (which the harness gates). A merge resolves each conflict once and needs only a plain `git push`; it is exactly what GitHub's own "Update branch" button does.

```bash
git fetch origin --prune
git merge origin/main      # then git push (no force needed)
```

- `CHANGELOG.md` carries a `merge=union` driver (`.gitattributes`), so concurrent `[Unreleased]` entries combine automatically rather than conflicting. Union merging re-adds lines rather than reconciling them, so a branch that merges or rebases **across a release** brings the entries it contributed back into `[Unreleased]`, where they read as unshipped work and would ship a second time. `scripts/Lint-Changelog.ps1` fails the build on that (and on two identical or near-identical entries in one subsection, the latter being a reworded entry whose original came back), so the `changelog-lint` job catches it at PR time; run it locally after a merge that spans a release. Duplicate `###` headers are not detected, so still eyeball the section.
- Only rebase when the user explicitly wants linear pre-squash history. If you do, and the merge backend reports a misleading "local changes would be overwritten" on a clean tree, `git -c rebase.backend=apply rebase origin/main` gets past it.
- **Stacked PRs: this section applies unchanged to the bottom layer, and never to the layers above it.** The bottom layer targets `main` and is squash-merged like any other branch, so merging `origin/main` into it is right for exactly the reasons above; a merge commit there does not break the stack (see "Stacked PRs for discovered work"). Every layer above is instead rebased onto the layer below with `git rebase --onto`, never merged into. Do not reach for `gh stack rebase` to bring a stack up to date: it rebases the bottom layer onto `main` too, which is the very thing this section argues against.

### Merging via gh CLI

`main` is protected by a ruleset that requires eleven status checks to pass before a merge is allowed: `build-and-test`, `database-tests`, `ldaps-tests`, `sql-tls-tests`, `deployment-boot`, `discover-base-images`, `scan-base-images-summary`, the three CodeQL analyses (`Analyze (actions)`, `Analyze (csharp)`, `Analyze (javascript-typescript)`), and `changelog-lint`. Zero approvals are required, but unresolved review threads block the merge.

`main` also has a **merge queue** (squash, one PR per merge group, up to five groups building at once, 90-minute timeout). A PR that passes its checks joins the queue; the queue builds it on a temporary `gh-readonly-queue/main/pr-<n>-<sha>` branch on top of `main` and the entries ahead of it, runs every required check again there (`merge_group` runs, on GitHub-hosted runners only), and merges it only if they pass. That is why a PR no longer has to be brought up to date with `main` by hand (see "Bringing a feature branch up to date with `main`" above): GitHub treats the queue's run as meeting the ruleset's up-to-date rule, which stays on. A PR merely behind `main` reports `mergeable_state: behind` and still merges through the queue (#2325 merged three commits behind on 2026-10-17). The queue was added because the up-to-date rule plus a fast-moving `main` kept PRs from ever merging.

**Never propose turning the up-to-date rule off** (`strict_required_status_checks_policy`). It is a control `engineering/COMPLIANCE_MAPPING.md` claims against NCSC's "Protect your code repository" (`engineering/DEVELOPER_GUIDE.md` section 7), and the queue already makes it free. Check those two documents before recommending any change to the `main` ruleset. (Rule added after a session recommended disabling it as redundant without reading either.)

Read the checks and the queue settings from the ruleset rather than from here if it matters; this has gone stale before. `gh api repos/TetronIO/JIM/rulesets/12062449 --jq '.rules[] | select(.type=="required_status_checks" or .type=="merge_queue")'` answers it in one call. Run that, and any `gh ... --jq` filter with double quotes inside it, from bash (the Bash tool on Windows): when PowerShell passes an argument to a native program it strips the inner double quotes, so the filter reaches `gh` as `.type==merge_queue` and fails. In PowerShell, escape each inner quote as `\"`, or pipe raw JSON to `ConvertFrom-Json` instead.

- Default merge command: `gh pr merge <n> --auto`. If the PR's checks have passed it joins the queue at once; otherwise auto-merge is armed and it joins the moment they pass. The queue sets the merge method (squash) and the repository deletes the head branch on merge, so `--squash` and `--delete-branch` add nothing (gh says "The merge strategy for main is set by the merge queue", and `autoMergeRequest.mergeMethod` reads `MERGE` whatever you pass; the queue still squashes). Run it as soon as the user okays the PR (see "Workflow & Git"), not after CI finishes.
- **Queued is not merged.** A queue entry whose `merge_group` checks fail, or that conflicts with `main`, is **removed from the queue**, and nothing re-adds it: fix the cause, push, and run `gh pr merge <n> --auto` again. The other entries carry on without it.
- An immediate `gh pr merge` failure right after `gh pr create` is **expected**, not a blocker. The checks haven't started yet. Don't escalate it; just use `--auto`.
- **Never use `--admin` to bypass.** It overrides the required checks, and with a queue it also skips the queue; the harness will (correctly) refuse it.

### Closing the loop after `--auto`

**Enabling auto-merge is not the end of the job; the PR is yours until it merges.** Start the watcher below as soon as the PR is open, whoever arms auto-merge (the user often does, as `gh pr merge --auto` may be refused to you), and keep it running until `Merged`: green CI is not done, and a conflict you foresee (two of your PRs editing `CHANGELOG.md`) is yours to fix when it lands, not the user's. Plenty holds a queued merge without anyone being told: a failed CodeQL analysis or `changelog-lint`, a review thread nobody resolved (the documentation review, `docs-review.yml`, posts one thread per finding on any PR that changes customer pages, about two minutes after it opens), a conflict, an unsigned commit, or a queue entry that failed and was removed. A waiter that only watches for `MERGED` waits on all of these forever while you believe you are done. (Rule sharpened after PRs merged with docs findings unread, and others sat blocked on red CodeQL with their agent gone.)

Run `scripts/Watch-PullRequest.ps1` with the **Bash tool and `run_in_background: true`**; it exits, saying why, on the first thing that needs you:

```bash
pwsh ./scripts/Watch-PullRequest.ps1 -Number <n>
```

| It reports | Do |
|---|---|
| `Merged` | Clean up (below). |
| `Closed` | Stop, and tell the user; do not clean up. |
| `ChecksFailed` | Read the failed check's log, fix the cause, push. |
| `UnresolvedThreads` | For each thread: fix it, or reply with why it stays; then **resolve** it (a reply alone does not clear the merge). See `/pr-merge`, "Resolve review threads", for the commands. |
| `RemovedFromQueue` | The queue dropped it. It names the `merge_group` checks that failed: read their logs (they ran against `main` plus the entries ahead, so a failure the PR's own run did not show is a real interaction with `main`), fix, push. For a conflict, merge `origin/main` in. Then `gh pr merge <n> --auto` again. A removal by hand is someone's decision: ask the user before re-adding. |
| `Conflict` | Merge `origin/main` in and push (never rebase; see below). |
| `Blocked` | Every check passed and no thread is open: check the head commit is signed and every required check ran (see "`failures: none` is not `mergeable`"). |

A PR sitting in the queue, or merely behind `main`, needs nothing and does not end the wait. After acting, run it again; repeat until `Merged`. A thread you leave open on purpose (a security finding waiting on the user's call) goes in `-AcknowledgedThreadIds` so it stops ending the wait. A Bash background command is the right primitive per the Monitor tool's own guidance: a single completion event is a command that exits when its condition holds. Don't ScheduleWakeup, don't sleep-poll between turns, don't proactively re-check; wait for the notification. It works in Claude Code on the web too: GraphQL is refused there, and the script falls back to REST and the relay's review-thread route on its own. In a web session, still `subscribe_pr_activity` (it wakes the session without a running command); the watcher is for a one-off read (`-Once`) or a session that cannot subscribe.

When it reports `Merged`, run cleanup:

```bash
git checkout main
git pull --ff-only
git fetch --prune
git branch -D <feature-branch>
```

Use `-D` (capital D), not `-d`. We squash-merge by default, so the feature branch's commits are not ancestors of `main` (main gets one new squash commit instead). `git branch -d` refuses with *"not fully merged"* in that case; `-D` is safe because the squash commit is already on `main`. If you were checked out on the feature branch when `gh pr merge` ran, the local ref may already have been auto-deleted, in which case `-D` will report "branch not found"; that is success, not failure.

## Changelog & Release

- Add entries under `## [Unreleased]` in `CHANGELOG.md` for user-facing changes (features, fixes, performance, changed behaviour, removals)
- Skip changelog entries for docs, CI/CD, dev tooling, refactoring, test-only, and trivial UI tweaks
- **User-facing changes need docs too:** a new feature or changed behaviour (a `✨`/`🔄` changelog entry) must update public docs under `docs/` in the same PR; CI (`changelog-lint`) enforces this, with an opt-out via a `Docs: n/a - <reason>` line in the PR body or the `docs-not-needed` label. Keep `engineering/` reference docs current too, but never retro-edit completed plans/PRDs. See `engineering/CLAUDE.md` → Keeping Documentation Current.
- **Never modify `VERSION` without explicit user instruction.** Use `/release <version>` to create a release.

> **Full audience/tone, categories, formatting, release procedure:** `engineering/CLAUDE.md`

## Resources

- **Architecture Guide:** `engineering/DEVELOPER_GUIDE.md`
- **Repository:** https://github.com/TetronIO/JIM
- **.NET 10:** https://learn.microsoft.com/dotnet/
- **EF Core:** https://learn.microsoft.com/ef/core/
- **Blazor:** https://learn.microsoft.com/aspnet/core/blazor/
- **MudBlazor:** https://mudblazor.com/
