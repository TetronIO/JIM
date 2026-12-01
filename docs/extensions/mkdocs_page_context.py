# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

"""Tell the jim_diagrams Markdown extension which page MkDocs is converting.

MkDocs only. A Python-Markdown extension is not told which page it is
converting, and the diagram renderer needs to know for two things: its errors
name the page and line, and a map's links to other pages ("connected-systems.md")
are resolved to the URLs the site serves. MkDocs rewrites Markdown links but not
links in raw HTML, which is what a diagram is.

Zensical runs no hooks, rewrites links in raw HTML itself, and leaves the
renderer's errors without a page name. Delete this file, and its entry under
hooks in mkdocs.yml, with the move to Zensical (#2415).
"""

import posixpath

import jim_diagrams


def on_page_markdown(markdown, page, config, files, **kwargs):
    def resolve(link):
        path, _, anchor = link.partition("#")
        if not path.endswith(".md"):
            return link  # a folder or file outside the Markdown pages, served as it is written
        target = files.get_file_from_path(posixpath.normpath(posixpath.join(posixpath.dirname(page.file.src_uri), path)))
        if target is None:
            raise jim_diagrams.DiagramError(f'the link "{link}" names a page that does not exist')
        return target.url_relative_to(page.file) + (f"#{anchor}" if anchor else "")

    jim_diagrams.set_page(page.file.src_uri, resolve)
    return markdown


def on_page_content(html, page, **kwargs):
    jim_diagrams.clear_page()
    return html
