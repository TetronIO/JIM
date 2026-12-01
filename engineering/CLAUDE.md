# Documentation Standards

> Guidelines for creating and maintaining JIM documentation.

## Feature Planning

JIM uses a two-document workflow for new features:

```
PRD (what & why)  -->  Implementation Plan (how)  -->  Code
   Developer writes      Claude generates             Claude implements
```

### Step 1: Write a PRD

A **Product Requirements Document** defines what to build and why. It is the input a developer writes to communicate requirements to Claude.

1. Run `jim-prd`; it prompts for a feature name and creates `engineering/prd/PRD_YOUR_FEATURE_NAME.md` from the template
2. Fill in all **required** sections (Problem Statement, Goals, Non-Goals, User Stories, Functional Requirements, Examples, Acceptance Criteria)
3. Fill in optional sections where relevant
4. Delete the comment block and any unused optional sections
5. Create a GitHub issue linking to the PRD

New PRDs start at the top level of `engineering/prd/` as `Status: Planned`, and move through `doing/` and `done/` as work progresses. See [PRD Filing](#prd-filing) below.

### Step 2: Generate an Implementation Plan

Ask Claude to read the PRD and generate an implementation plan. Claude will:
- Research the codebase to understand affected areas
- Propose a phased implementation approach
- Identify files to modify, risks, and mitigations
- Add the plan sections below the PRD content (or in a separate document if the PRD is large)

The implementation plan follows the structure guidelines below.

### Step 3: Implement

Once the plan is approved, Claude implements phase by phase, building and testing as it goes.

### PRD Template

See [`engineering/prd/PRD_TEMPLATE.md`](prd/PRD_TEMPLATE.md) for the full template with guidance comments.

**Required PRD sections:** Problem Statement, Goals, Non-Goals, User Stories, Functional Requirements, Examples and Scenarios, Acceptance Criteria.

**Optional PRD sections:** Non-Functional Requirements, Constraints, Affected Areas, Dependencies, Open Questions, Additional Context.

### Implementation Plan Structure

When creating the implementation plan (either appended to the PRD or as a separate document):

1. **Create a plan document in `engineering/plans/`:**
   - Use uppercase filename with underscores: e.g., `PROGRESS_REPORTING.md`, `SCIM_SERVER_DESIGN.md`
   - Include comprehensive details: Overview, Architecture, Implementation Phases, Success Criteria, Benefits
   - Keep plan focused but detailed enough for implementation

2. **Create a GitHub issue:**
   - Brief description of the feature/change
   - Link to the plan document for full details
   - Assign to appropriate milestone
   - Add relevant labels (enhancement, bug, documentation, etc.)
   - Set the Priority and Effort issue fields (mandatory; values and commands in the root `CLAUDE.md`, "Workflow & Git")
   - Example: "See full implementation plan: [`engineering/plans/done/PROGRESS_REPORTING.md`](plans/done/PROGRESS_REPORTING.md)"

3. **Add the issue number back to the plan document header:**
   - After creating the issue, add an `Issue` line to the plan document header referencing the GitHub issue
   - Example: `- **Issue:** [#123](https://github.com/TetronIO/JIM/issues/123)`
   - This creates a two-way link: issue → plan doc, and plan doc → issue

3. **Plan structure guidelines:**
   - **Overview**: Brief summary of what and why
   - **Business Value**: Problem being solved and benefits
   - **Technical Architecture**: Current state, proposed solution, data flow
   - **Implementation Phases**: Numbered phases with specific deliverables
   - **Success Criteria**: Measurable outcomes
   - **Benefits**: Performance, UX, architecture improvements
   - **Dependencies**: External packages, services, infrastructure
   - **Risks & Mitigations**: Potential issues and solutions

---

## PRD Filing

PRDs follow the same three-state lifecycle as plan documents, filed by their current state:

| Location | Status | Description |
|----------|--------|-------------|
| `engineering/prd/` | `Planned` | Written and reviewed, but implementation has not started |
| `engineering/prd/doing/` | `Doing` | Implementation is underway |
| `engineering/prd/done/` | `Done` | Implemented; the PR that closes the GitHub issue carries the move (or remaining items explicitly deferred) |

The lifecycle:

1. **Created** by `jim-prd` at the top level of `engineering/prd/` with `- **Status:** Planned`.
2. **When work starts:** change the status to `- **Status:** Doing` and `git mv` the PRD into `engineering/prd/doing/`, in the first implementation commit on the feature branch, never as a PR of its own.
3. **When implemented:** change the status to `- **Status:** Done` and `git mv` the PRD into `engineering/prd/done/` **in the PR that closes the issue** (the one whose description says `Closes #n`). A squash-merge lands the code and the lifecycle change together, and the issue closes at the same moment, so folder, status and issue never disagree. Do not wait for the merge and then open a second PR for the move: the issue only closes when that PR merges, so a rule that waits for closure can never be satisfied inside the PR, and every feature ends up costing two merges. (Rule sharpened after #1714 was a docs-only PR whose sole content was the move #1711 should have carried.)

**The Status field and the folder must always agree.** The folder gives the at-a-glance view; the Status field is what a reader sees when they open the document. Update both in the same commit.

`PRD_TEMPLATE.md` stays at the top level permanently; it is the template, not a PRD, and carries no lifecycle status.

Where a PRD's implementation deferred or dropped scope, add a **Note** line below the status, as plans do:

```markdown
- **Status:** Done
- **Note:** Rollback / restore deferred until there is demand; tracked under [#942](https://github.com/TetronIO/JIM/issues/942).
```

For a `Doing` PRD, a parenthetical qualifier is encouraged so the state is legible without reading the plan:

```markdown
- **Status:** Doing (Phases 1-2 complete; connector schema discovery outstanding)
```

**Moving a PRD is subject to the same cross-reference rule as plans** (see below): PRDs are linked to from plan documents (`- **PRD:** [...]`) and from each other, and moving one changes both the inbound paths and the relative depth of its own outbound links. Search for the filename before completing the move.

> **Note on retro-editing:** the "point-in-time records are exempt" rule under [Keeping Documentation Current](#keeping-documentation-current) means do not rewrite a completed PRD's *content* to reflect later product changes. It does **not** exempt the Status field or link hygiene: status transitions and cross-reference fixes are lifecycle mechanics and must be kept accurate.

---

## Plan Document Filing

Plan documents are filed in one of three locations based on their current state:

| Location | Status | Description |
|----------|--------|-------------|
| `engineering/plans/` | `Planned` | Not yet started: design and future work |
| `engineering/plans/doing/` | `Doing` | Partially implemented or actively being worked on |
| `engineering/plans/done/` | `Done` | Fully implemented (or remaining items explicitly deferred/dropped); moved here by the PR that closes the issue, not after it merges |

**Move plans between folders** as their status changes. Use `git mv` to preserve history.

**IMPORTANT: Update all cross-references when moving documents:**
When moving a document between `engineering/plans/`, `engineering/plans/doing/`, and `engineering/plans/done/` (or between the equivalent `engineering/prd/` folders), you **MUST** search for and update all relative links that reference the moved file. This includes:
- Links **to** the moved file from other documents (the path has changed)
- Links **from** the moved file to other documents (the relative path depth has changed)

Use `grep` or equivalent to find all references to the filename before completing the move.

### Plans and specs never belong under `docs/`

The `docs/` directory is reserved for the customer-facing MkDocs site. Implementation plans, design specs, and any other internal engineering artefacts MUST live under `engineering/plans/` (or the appropriate `engineering/` subdirectory), never under `docs/`.

If a Claude Code plugin or agent skill (for example, the `superpowers` plugin's plan/spec generators) proposes writing to a path like `docs/superpowers/plans/…` or `docs/superpowers/specs/…`, **redirect the output to `engineering/plans/`** (or `engineering/plans/done/` if the plan is already implemented). Do not accept the plugin default.

Symptoms that indicate this has happened:
- A new `docs/superpowers/` (or any other top-level `docs/<tool-name>/`) directory appears
- `mkdocs build --strict` warns "The following pages exist in the docs directory, but are not included in the 'nav' configuration" for files under that directory
- Internal plan or spec content becomes publicly reachable at `https://docs.junctional.io/<tool-name>/...`

The fix is the same in each case: `git mv` the files into `engineering/plans/` (matching the `Status` of the work: top-level for planned, `doing/` for in-progress, `done/` for completed), remove the now-empty `docs/<tool-name>/` tree, and add the standard Status + Issue header to the plan document.

### Document Header

Every plan document must include a status line and an issue link near the top:

```markdown
- **Status:** Planned
- **Issue:** [#123](https://github.com/TetronIO/JIM/issues/123)
```

```markdown
- **Status:** Doing (Phases 1–3 complete)
- **Issue:** [#123](https://github.com/TetronIO/JIM/issues/123)
```

```markdown
- **Status:** Done
- **Issue:** [#123](https://github.com/TetronIO/JIM/issues/123)
```

Only use these three values. For done plans where some items were deferred, add a brief **Note** line below:

```markdown
- **Status:** Done
- **Note:** Phase 4 (OpenLDAP support) deferred; implement when OpenLDAP connector is needed.
```

### Phase Completion

Mark individual phase headings with `✅` when implemented:

```markdown
### Phase 1: Foundation ✅

### Phase 2: API Layer ✅

### Phase 3: UI (Future)
```

This makes it easy to see at a glance what has been done within a partially-implemented plan.

---

## Documentation Organisation

Internal engineering artefacts live under `engineering/`; the customer-facing MkDocs site lives under `docs/` (see [Plans and specs never belong under `docs/`](#plans-and-specs-never-belong-under-docs)).

- `engineering/prd/` - Planned PRDs, plus `PRD_TEMPLATE.md`
- `engineering/prd/doing/` - PRDs whose implementation is underway
- `engineering/prd/done/` - Implemented PRDs
- `engineering/plans/` - New/planned feature plans and design documents
- `engineering/plans/doing/` - Partially implemented or in-progress plans
- `engineering/plans/done/` - Completed plans
- `engineering/notes/` - Investigation notes and point-in-time analysis
- `engineering/` - Active guides and references (current/completed work)
  - `CAUSALITY_REFERENCE.md` - Every causal edge, reason code, sync outcome and RPEI error member, generated from the enums, with ordinal, meaning, producing type and portal rendering
  - `COMPLIANCE_MAPPING.md` - Security framework and standards compliance mapping
  - `DATABASE_GUIDE.md` - PostgreSQL configuration, connection pooling, and backup/restore
  - `DEVELOPER_GUIDE.md` - Comprehensive development guide
  - `DOCUMENTATION_STANDARD.md` - The rules for public documentation (`docs/`), with rule IDs, tiers and how they are enforced
  - `INTEGRATION_TESTING.md` - Integration testing guide
  - `plans/done/MVP_DEFINITION.md` - MVP completion record and future roadmap
  - `RELEASE_PROCESS.md` - Release and deployment procedures

---

## AI Assistant Context Documents

JIM has context documents for use with AI assistant platforms (Claude Desktop, ChatGPT, etc.) for ideation and research:
- `engineering/JIM_AI_ASSISTANT_INSTRUCTIONS.md` - System prompt/instructions to copy
- `engineering/JIM_AI_ASSISTANT_CONTEXT.md` - Comprehensive context document to upload

**Document Versioning:**
Both documents include a `Document Version` field in their header. This version tracks the document content independently from the JIM product version and makes it easy to verify whether the latest version is deployed to external AI assistant platforms.

- Increment the version (e.g., `1.1` → `1.2`) whenever the document content is updated
- Update the `Last Updated` date at the same time
- The version allows quick comparison between the repository copy and deployed copies

**Keep these updated when:**
- Project status changes significantly (update Section 8 - Current Status)
- New connectors are added (update Section 4 - Connectors)
- Architecture changes materially (update Section 2 - Architecture)
- Key terminology or concepts change (update Section 11 - Glossary)

---

## Security and Compliance Documentation

JIM follows strict security development practices aligned with NCSC, CISA, OWASP ASVS, and UK Software Security Code of Practice standards. Full details are in:
- `engineering/COMPLIANCE_MAPPING.md` - Complete security framework and standards mapping
- `engineering/DEVELOPER_GUIDE.md` - Security development guidelines and patterns

---

## Keeping Documentation Current

Documentation is part of the definition of done, not a follow-up. Any change that alters behaviour an administrator can observe must update the relevant documentation **in the same PR**:

- **Public documentation (`docs/`)** is the customer-facing how-to, reference, and concept material. New features and changed behaviour must be documented here. This is mechanically enforced: a PR that adds a ✨ (new feature) or 🔄 (changed behaviour) entry to the changelog must also change a file under `docs/`, or opt out explicitly (see Enforcement below). *How* to change the page is the documentation standard ([`DOCUMENTATION_STANDARD.md`](DOCUMENTATION_STANDARD.md)): rewrite what the change made wrong rather than appending to it (MNT-1, MNT-2), and keep to the page's type and size budget (which `changelog-lint` checks) and to its voice (which the reviewer checks).
- **Engineering reference documentation (`engineering/`)** is the architecture guide, developer guide, and living design docs. Keep these current when a change makes them stale (a new component, a changed data flow, a superseded design decision). This is a judgement call, not mechanically enforced; the PR template prompts for it.
- **Point-in-time records are exempt.** Do **not** retro-edit completed plans (`engineering/plans/done/`) or PRDs to reflect later changes; they capture a decision at a moment in time. Update the living reference docs instead.

If documentation genuinely is not needed for a user-facing change, say why: add a `Docs: n/a - <reason>` line to the PR description, or apply the `docs-not-needed` label.

## Changelog Maintenance

The project uses [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) format. Entries must be kept up to date as changes are made, not deferred until release time.

**Audience and tone:**
The changelog is a **customer-facing product document**. The audience is administrators and decision-makers wanting to know what's new. Entries should make JIM appear useful, reliable, sophisticated, and exciting; written with light product/marketing polish that conveys a capable team shipping a great product.
- Write entries as product changes, not developer notes: focus on the benefit or outcome, not the implementation detail
- Use a leading emoji per entry to add energy and visual scanning context (e.g. ✨ for new features, 🐛 for fixes, ⚡ for performance, 🔒 for security)
- The emoji stay in `CHANGELOG.md` and the GitHub release notes; the docs site's Changelog page strips them (`docs/extensions/jim_changelog.py`), because the docs site uses no emoji (STY-1)
- Do NOT include: internal refactoring, test changes, developer tooling, CI/CD tweaks, or anything that has no user-facing impact
- Trivial changes (renamed a CSS class, moved a file, updated a comment) do NOT belong in the changelog

**Length and style, keep entries succinct:**
- **Target one sentence per entry; two at most.** If you cannot say it in two sentences, the entry is doing too much; trim or split it.
- A reader should be able to scan the entry in a few seconds and know whether it affects them.
- Lead with the customer-visible outcome ("Safari sign-in no longer fails with...", "The bundled X template now persists at production speed without..."), then optionally one short clause naming the underlying mechanism at a high level (e.g. "rewritten to use PostgreSQL `COPY` binary import"). Stop there.
- **Do NOT include in changelog entries** (these belong in commit messages, PR descriptions, or code comments, not the changelog):
  - Internal class, method, file, or property names (e.g. `SaveChanges`, EF change tracker, `SecurePolicy=SameAsRequest`)
  - Step-by-step explanations of what was wrong and how it was fixed
  - Browser/framework default behaviour explanations
  - Quantitative internals (parameter counts, SQL round-trip counts, exact byte sizes) unless the number itself is the customer-visible benefit
  - Multi-clause sentences chaining "previously X happened because Y, now Z does W because..."
- **Test before committing:** would an administrator skimming release notes care about this sentence? If the detail only matters to someone reading the diff, cut it.

**When to add an entry:**
- Add an entry under `## [Unreleased]` with each commit or PR that introduces user-facing changes
- This includes: new features, bug fixes, performance improvements, changed behaviour, and removed functionality

**When NOT to add an entry:**
- Documentation-only changes (`.md` files, `docs/` updates)
- CI/CD workflow changes (`.github/workflows/`)
- Development tooling changes (`.editorconfig`, devcontainer config)
- Refactoring with no user-facing impact
- Test-only changes
- Trivial UI tweaks with no meaningful user impact

**Categories (use as applicable):**
- **Added**: new features or capabilities
- **Changed**: modifications to existing behaviour
- **Fixed**: bug fixes
- **Performance**: optimisations and performance improvements
- **Removed**: removed features (use sparingly)

**Formatting conventions (match existing style):**
- Use `####` subheadings to group related entries under a larger feature (e.g., `#### Scheduler Service (#168)`)
- Reference GitHub issue numbers where applicable (e.g., `(#123)`)
- Keep entries concise: one line per change, describe what changed from the user's perspective
- Lead each entry with an appropriate emoji (✨ new, 🐛 fix, ⚡ performance, 🔄 changed, 🗑️ removed, 🔒 security, 📦 deployment/infrastructure, 🖥️ UI/UX)

**Enforcement:** `scripts/Lint-Changelog.ps1` (run on PRs via the `changelog-lint` workflow, and at release time) hard-fails any entry that does not lead with one of the canonical emojis above, and warns on entries that look internal (test scenarios, EF Core internals, `*Async` names) or are too long. An off-list emoji almost always means the entry is not customer-facing and should be removed.

It also catches **duplicated entries** within a subsection: identical entries hard-fail, near-identical entries (three quarters or more of their words in common) hard-fail, and two entries that open with the same eight words and then diverge warn. This is the `merge=union` failure mode made mechanical: when an entry is rewritten (typically tightened at release time) while another branch still carries the original, the union driver keeps both, and the pair reads as one feature announced twice. The word-overlap threshold is measured against the file's history: the closest pair of genuinely different entries scores 0.56, every re-add 0.63 or more, and the two that reached `main` 0.97 and 1.0. If either check fires, keep the version you want and delete the other; do not reword one to silence it. (The near-identical check was added after the original #1119 wording came back beside its #1547 rewrite and, opening the same way, only warned.)

And it catches the same failure mode **across a release**, which is the more damaging half: union merging re-adds lines rather than reconciling them, so a branch that merges or rebases across a release brings the entries it contributed back into `[Unreleased]`, where they read as unshipped work and would be announced a second time in the next release notes. An `[Unreleased]` entry identical or near-identical to one in a released section hard-fails, naming the version it shipped in; one that merely opens with the same eight words warns, because a genuine follow-up on shipped work looks the same at the start. Delete the re-add; never "fix" it by rewording. When this check was added it found seven such entries already sitting in `[Unreleased]`, the whole of 0.14.0's Security section bar one, resurrected by merges after that release; two of the seven had been reworded since shipping, and only the near-identical check sees those.

The same `changelog-lint` workflow also runs `scripts/Lint-DocsCoupling.ps1`, which enforces **public docs coupling**: a PR that adds a ✨ or 🔄 entry must also change a file under `docs/`, or opt out with a `Docs: n/a - <reason>` line in the PR body (a reason is required) or the `docs-not-needed` label. Only entries the PR *itself* adds count: the script diffs the `[Unreleased]` user-facing entries against the base branch (`BASE_SHA`), so a feature entry that another PR already merged does not tax every unrelated PR (a Dependabot bump, a CI tweak) opened before the next release. This is the mechanical backstop for the "Keeping Documentation Current" rule above; it covers public docs only, because engineering-doc staleness cannot be inferred from a changelog entry.

**At release time:** Move all `[Unreleased]` entries to a new version section and update comparison links at the bottom of the file. See Release Process below.

---

## Release Process

**CRITICAL: NEVER modify the `VERSION` file without explicit user instruction to create a release.**

The `VERSION` file is the single source of truth for JIM's version number. It feeds into:
- All .NET assembly versions (via `Directory.Build.props`)
- Docker image tags (via release workflow)
- PowerShell module version (updated at release time)

**Versioning scheme:** [Semantic Versioning](https://semver.org/), `X.Y.Z` with optional prerelease suffix (e.g., `0.3.0-alpha`).

**What triggers a version bump:**
- New feature releases
- Breaking changes
- Significant bug fix batches
- User explicitly requesting a release

**What does NOT trigger a version bump:**
- Documentation changes
- Diagram regeneration
- CI/CD improvements
- Development tooling changes
- Refactoring without user-facing changes

**To create a release:** Use `/release <version>`; the skill handles VERSION, CHANGELOG, PowerShell manifest, documentation review, commit, tag, and push.

> **Full release process, air-gapped deployment, and Docker image details:** See `RELEASE_PROCESS.md`
