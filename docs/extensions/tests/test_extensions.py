# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

"""Unit tests for the docs site's Markdown extensions (#2415).

jim_diagrams and jim_changelog run as Python-Markdown extensions rather than as
MkDocs hooks, so any generator that runs Python-Markdown extensions (MkDocs
today, Zensical next) renders diagrams and the changelog the same way. These
tests drive them through Python-Markdown itself, as a generator does.

Run from the repository root:

    python3 -m unittest discover -s docs/extensions/tests

Python-Markdown and PyYAML come with the docs toolchain (docs/requirements.txt);
without them these tests are skipped and test_diagrams.py still runs.
"""

import json
import re
import sys
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent))

import jim_changelog  # noqa: E402
import jim_diagrams  # noqa: E402

try:
    import markdown
    import yaml  # noqa: F401
    HAVE_TOOLCHAIN = True
except ImportError:
    HAVE_TOOLCHAIN = False


def fixture(name):
    """A fixture spec, written as the YAML a page holds (JSON is valid YAML)."""
    return json.dumps(json.loads((HERE / "fixtures" / f"{name}.json").read_text(encoding="utf-8"))[0])


def map_with_page_link():
    """The map fixture, with one node linking to another page rather than an anchor on its own."""
    spec = json.loads((HERE / "fixtures" / "map.json").read_text(encoding="utf-8"))[0]
    spec["nodes"][0]["link"] = "connectors/index.md#settings"
    return json.dumps(spec)


def fence(spec):
    return f"```jim-diagram\n{spec}\n```\n"


def convert(text, *extensions):
    return markdown.Markdown(extensions=list(extensions) or ["jim_diagrams"]).convert(text)


@unittest.skipUnless(HAVE_TOOLCHAIN, "Python-Markdown and PyYAML come with the docs toolchain")
class DiagramExtensionTests(unittest.TestCase):
    def tearDown(self):
        jim_diagrams.clear_page()

    def test_a_fence_becomes_a_diagram(self):
        out = convert("# Page\n\n" + fence(fixture("flow")))
        self.assertIn('<div class="jim-dg jim-dg-flow">', out)
        self.assertNotIn("jim-diagram\n", out)
        self.assertNotIn("archetype", out)

    def test_the_rendered_diagram_matches_the_renderer(self):
        spec = fixture("flow")
        jim_diagrams.set_page("concepts/index.md")
        out = convert(fence(spec))
        expected = jim_diagrams.replace_fences(fence(spec), "concepts/index.md")
        self.assertIn(expected.strip(), out)

    def test_without_a_page_each_diagram_on_the_page_has_its_own_ids(self):
        out = convert(fence(fixture("flow")) + "\nBetween.\n\n" + fence(fixture("flow")))
        ids = re.findall(r'id="(jimdg-[^"]+)-w-t"', out)
        self.assertGreaterEqual(len(ids), 2)
        self.assertEqual(len(ids), len(set(ids)))

    def test_without_a_page_map_links_are_left_as_written(self):
        out = convert(fence(map_with_page_link()))
        self.assertIn('<a href="connectors/index.md#settings" class="jimdg-dg-link">', out)

    def test_a_page_resolves_map_links_and_names_the_ids(self):
        jim_diagrams.set_page("concepts/index.md", resolve=lambda link: f"RESOLVED/{link}")
        out = convert(fence(map_with_page_link()))
        self.assertIn('<a href="RESOLVED/connectors/index.md#settings" class="jimdg-dg-link">', out)
        self.assertIn('<a href="#connected-system" class="jimdg-dg-link">', out)
        self.assertIn(f'id="jimdg-{jim_diagrams.page_slug("concepts/index.md")}-1-w-t"', out)

    def test_clearing_the_page_forgets_it(self):
        jim_diagrams.set_page("concepts/index.md", resolve=lambda link: f"RESOLVED/{link}")
        jim_diagrams.clear_page()
        out = convert(fence(map_with_page_link()))
        self.assertNotIn("RESOLVED/", out)

    def test_a_bad_spec_fails_the_build_and_names_the_page(self):
        jim_diagrams.set_page("concepts/broken.md")
        with self.assertRaises(Exception) as caught:
            convert("Intro.\n\n" + fence("archetype: nonsense\ntitle: T\ndesc: D"))
        self.assertIn("jim-diagram", str(caught.exception))
        self.assertIn("concepts/broken.md:3", str(caught.exception))

    def test_a_page_with_no_fence_is_unchanged(self):
        text = "# Page\n\n```yaml\narchetype: flow\n```\n"
        self.assertEqual(convert(text, "jim_diagrams"), markdown.Markdown().convert(text))


CHANGELOG = """# Changelog

All notable changes to JIM are documented in this file.

## [Unreleased]

### Added

- ✨ Something not yet shipped

## [1.1.0] - 2026-11-30

### Added

- ✨ Password Synchronisation to Entra ID

### Fixed

- \U0001F41B A fix with an emoji

## [1.0.0] - 2026-11-20

- First release

[1.1.0]: https://example.com/1.1.0
"""


@unittest.skipUnless(HAVE_TOOLCHAIN, "Python-Markdown comes with the docs toolchain")
class ChangelogExtensionTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.path = Path(self.temp.name) / "CHANGELOG.md"
        self.path.write_text(CHANGELOG, encoding="utf-8")
        self.original = jim_changelog.CHANGELOG
        jim_changelog.CHANGELOG = self.path

    def tearDown(self):
        jim_changelog.CHANGELOG = self.original
        self.temp.cleanup()

    def page(self):
        return "# Changelog\n\nOur introduction.\n\n" + jim_changelog.PLACEHOLDER + "\n"

    def test_the_placeholder_becomes_the_released_versions(self):
        out = convert(self.page(), "jim_changelog")
        self.assertIn("Our introduction.", out)
        self.assertEqual(len(re.findall(r"<h2[^>]*>", out)), 2)
        self.assertIn("1.1.0", out)
        self.assertIn("1.0.0", out)

    def test_unreleased_work_and_the_preamble_are_left_out(self):
        out = convert(self.page(), "jim_changelog")
        self.assertNotIn("Unreleased", out)
        self.assertNotIn("not yet shipped", out)
        self.assertNotIn("All notable changes", out)

    def test_entry_emoji_are_stripped(self):
        out = convert(self.page(), "jim_changelog")
        self.assertIn("Password Synchronisation to Entra ID", out)
        self.assertNotIn("✨", out)
        self.assertNotIn("\U0001F41B", out)

    def test_released_headings_carry_the_tag_icon(self):
        self.assertIn("## :material-tag-outline: [1.1.0]", jim_changelog.released(CHANGELOG))

    def test_a_page_without_the_placeholder_is_unchanged(self):
        text = "# Elsewhere\n\nNothing to insert.\n"
        self.assertEqual(convert(text, "jim_changelog"), markdown.Markdown().convert(text))

    def test_a_changelog_with_no_release_fails(self):
        self.path.write_text("# Changelog\n\n## [Unreleased]\n\n- ✨ x\n", encoding="utf-8")
        with self.assertRaises(ValueError):
            convert(self.page(), "jim_changelog")


if __name__ == "__main__":
    unittest.main()
