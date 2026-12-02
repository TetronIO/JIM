# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

"""Publish only released versions of CHANGELOG.md on the docs site.

CHANGELOG.md opens with contributor-facing preamble (the Keep a Changelog and
Semantic Versioning notes) and an [Unreleased] section of work not yet shipped.
Neither belongs in customer documentation, so docs/reference/changelog.md
carries its own introduction and this extension replaces the placeholder there with
the changelog from the first released version onwards. The link definitions at
the foot of the file come along with it.

Each changelog entry leads with an emoji naming its kind (a convention for the
changelog itself, see engineering/CLAUDE.md, which the GitHub release notes
keep). The docs site uses no emoji (STY-1 in engineering/DOCUMENTATION_STANDARD.md),
so each entry's leading emoji is stripped; the section headings (Added,
Fixed and so on) already say what kind each entry is.

It runs as a Python-Markdown extension (markdown_extensions in mkdocs.yml), not
as a MkDocs hook, so any generator that runs Python-Markdown extensions builds
the page the same way (#2415). A generator does not say which page an extension
is converting, so the placeholder alone marks where the changelog goes.
scripts/Test-BuiltDocsSite.ps1 checks the built page lists every release.
"""

import re
from pathlib import Path

PLACEHOLDER = "<!-- released-changelog -->"
CHANGELOG = Path(__file__).resolve().parents[2] / "CHANGELOG.md"

# A released version heading, such as "## [0.16.0] - 2026-09-29".
FIRST_RELEASE = re.compile(r"^## \[\d", re.MULTILINE)
RELEASE_HEADING = re.compile(r"^## \[", re.MULTILINE)

# An entry's leading emoji: a list marker, then one emoji (with its variation
# selector, if any) and the space after it. The marker and indent are kept. The
# emoji pattern is STY-1's, from scripts/Test-DocsConformance.ps1 (described
# there) and scripts/Test-DocsSite.ps1; keep the three in step.
LEADING_EMOJI = re.compile(
    r"^([ \t]*[-*] )"
    r"(?:[\u2600-\u27BF\u2B05-\u2B07\u2B1B\u2B1C\u2B50\u2B55\u231A\u231B\u23E9-\u23FA"
    r"\u2139\u24C2\u25AA\u25AB\u25B6\u25C0\u25FB-\u25FE\u21A9\u21AA\u2934\u2935"
    r"\u3030\u303D\u3297\u3299\u203C\u2049\U0001F000-\U0001FAFF]\uFE0F?|\S\uFE0F)[ \t]*",
    re.MULTILINE,
)


def released(text):
    """The released versions of a changelog's text, ready to insert into the page."""
    match = FIRST_RELEASE.search(text)
    if match is None:
        raise ValueError("CHANGELOG.md has no released version heading")
    published = LEADING_EMOJI.sub(r"\1", text[match.start():])
    return RELEASE_HEADING.sub("## :material-tag-outline: [", published)


def makeExtension(**kwargs):  # noqa: N802 - the name Python-Markdown looks for
    from markdown.extensions import Extension
    from markdown.preprocessors import Preprocessor

    class ChangelogPreprocessor(Preprocessor):
        def run(self, lines):
            if not any(line.strip() == PLACEHOLDER for line in lines):
                return lines
            changelog = released(CHANGELOG.read_text(encoding="utf-8"))
            return "\n".join(changelog if line.strip() == PLACEHOLDER else line for line in lines).split("\n")

    class ChangelogExtension(Extension):
        def extendMarkdown(self, md):  # noqa: N802
            # Ahead of every built-in preprocessor, as the MkDocs hook ran: the placeholder is an HTML
            # comment, which the html_block preprocessor would otherwise set aside as raw HTML.
            md.preprocessors.register(ChangelogPreprocessor(md), "jim_changelog", 41)

    return ChangelogExtension(**kwargs)
