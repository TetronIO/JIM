# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

<#
.SYNOPSIS
    Checks a built documentation site for what a generator can lose without a
    warning: diagrams, the changelog, link rules and the image lightbox.

.DESCRIPTION
    A clean strict build is not proof of a correct site. Zensical (the planned
    replacement for MkDocs, #2415) skips configuration it does not support
    without a warning, and enforces neither the absolute-link nor the
    missing-from-nav validation that MkDocs does. A trial build passed
    --strict with every generated diagram printed as its raw spec and an empty
    changelog page. These checks read only the Markdown sources, mkdocs.yml,
    CHANGELOG.md and the built HTML, so they hold whichever generator built
    the site:

      1. Generated diagrams: every page shows as many rendered diagrams
         (div.jim-dg; a hand-drawn concept SVG in div.jim-dg-concept is not
         one) as it has jim-diagram specs, counted the way
         docs/extensions/jim_diagrams.py finds them.
      2. Changelog: the built changelog page has a heading for every released
         version in CHANGELOG.md (docs/extensions/jim_changelog.py).
      3. Absolute links: no built page links from the site root (/path), which
         breaks if the site is ever served below the domain root. The 404 page
         is exempt: the theme writes its links from the site root on purpose.
      4. Pages missing from the nav: every Markdown page is in mkdocs.yml's nav,
         unless exclude_docs or not_in_nav leaves it out.
      5. Image lightbox: every image in a page's content is wrapped by the
         lightbox (an <a class="glightbox">), unless it opts out with off-glb.

    Every failing check is reported before the script exits. Run by
    Test-DocsSite.ps1 after the build.

.PARAMETER SiteDir
    The built site.

.PARAMETER DocsDir
    The Markdown sources. Defaults to docs.

.PARAMETER ConfigPath
    The site configuration. Defaults to mkdocs.yml.

.PARAMETER ChangelogPath
    The changelog the changelog page is built from. Defaults to CHANGELOG.md.

.EXAMPLE
    pwsh -File ./scripts/Test-BuiltDocsSite.ps1 -SiteDir ./site
    Checks the site built into ./site.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$SiteDir,
    [string]$DocsDir = 'docs',
    [string]$ConfigPath = 'mkdocs.yml',
    [string]$ChangelogPath = 'CHANGELOG.md'
)

$ErrorActionPreference = 'Stop'

foreach ($path in $SiteDir, $DocsDir, $ConfigPath) {
    if (-not (Test-Path -LiteralPath $path)) {
        Write-Error "'$path' not found."
        exit 2
    }
}
$site = (Resolve-Path -LiteralPath $SiteDir).Path
$docs = (Resolve-Path -LiteralPath $DocsDir).Path
$config = Get-Content -LiteralPath $ConfigPath -Raw

# A block scalar or list under a top-level key of mkdocs.yml (exclude_docs: |, nav:), as its lines.
function Get-ConfigBlock([string]$Key) {
    $match = [regex]::Match($config, "(?ms)^$Key\s*:\s*\|?[ \t]*\r?\n(.*?)(?=^\S|\z)")
    if (-not $match.Success) { return @() }
    @($match.Groups[1].Value -split '\r?\n' | ForEach-Object { $_.Trim() } | Where-Object { $_ -and -not $_.StartsWith('#') })
}

# Whether a docs-relative path matches a gitignore-style pattern, as exclude_docs and not_in_nav use them:
# "name" matches that file or folder at any depth, "dir/" a folder at any depth, "/path" from the docs root.
function Test-DocsPattern([string]$Path, [string]$Pattern) {
    $folder = $Pattern.EndsWith('/')
    $pattern = $Pattern.TrimEnd('/')
    $anchored = $pattern.StartsWith('/') -or $pattern.Contains('/')
    $pattern = $pattern.TrimStart('/')
    $parts = $Path -split '/'
    if ($anchored) {
        if ($Path -like $pattern) { return -not $folder }
        return $Path -like "$pattern/*"
    }
    for ($i = 0; $i -lt $parts.Count; $i++) {
        $isLast = $i -eq $parts.Count - 1
        if ($parts[$i] -like $pattern -and -not ($folder -and $isLast)) { return $true }
    }
    $false
}

# Where a page is served from, as both generators lay the site out (use_directory_urls).
function Get-BuiltPath([string]$Page) {
    $stem = $Page -replace '\.md$', ''
    if ($stem -eq 'index' -or $stem.EndsWith('/index')) { return "$stem.html" }
    "$stem/index.html"
}

# The page content only: the theme's header, nav and footer carry images and links of their own.
function Get-Article([string]$Html) {
    $match = [regex]::Match($Html, '(?s)<article\b.*?</article>')
    if ($match.Success) { $match.Value } else { '' }
}

$excluded = @(Get-ConfigBlock 'exclude_docs') + @(Get-ConfigBlock 'not_in_nav')
$pages = @(Get-ChildItem -LiteralPath $docs -Recurse -File -Filter '*.md' |
    ForEach-Object { [System.IO.Path]::GetRelativePath($docs, $_.FullName) -replace '\\', '/' } |
    Where-Object { $page = $_; -not ($excluded | Where-Object { Test-DocsPattern $page $_ }) } |
    Sort-Object)
$builtPages = @(Get-ChildItem -LiteralPath $site -Recurse -File -Filter '*.html' |
    ForEach-Object { [System.IO.Path]::GetRelativePath($site, $_.FullName) -replace '\\', '/' } | Sort-Object)

$failures = [ordered]@{}
function Add-Failure([string]$Check, [string]$Detail) {
    if (-not $failures.Contains($Check)) { $failures[$Check] = [System.Collections.Generic.List[string]]::new() }
    $failures[$Check].Add($Detail)
}

# 1. Generated diagrams. The pattern is jim_diagrams.py's FENCE: a fence at the start of a line, closed by a bare one.
$fence = [regex]::new('(?ms)^```jim-diagram[ \t]*\r?\n.*?^```[ \t]*\r?$')
$diagramCount = 0
foreach ($page in $pages) {
    $specs = $fence.Matches((Get-Content -LiteralPath (Join-Path $docs $page) -Raw)).Count
    if (-not $specs) { continue }
    $diagramCount += $specs
    $built = Join-Path $site (Get-BuiltPath $page)
    $rendered = if (Test-Path -LiteralPath $built) { ([regex]::Matches((Get-Content -LiteralPath $built -Raw), '<div class="jim-dg jim-dg-(?!concept")')).Count } else { 0 }
    if ($rendered -ne $specs) { Add-Failure 'Generated diagrams' "${page}: $specs jim-diagram spec(s), $rendered rendered" }
}

# 2. Changelog page: a heading per released version. A release heading's id starts with its version number.
$changelogPage = 'reference/changelog.md'
if ($pages -contains $changelogPage -and (Test-Path -LiteralPath $ChangelogPath)) {
    $released = ([regex]::Matches((Get-Content -LiteralPath $ChangelogPath -Raw), '(?m)^## \[\d')).Count
    $built = Join-Path $site (Get-BuiltPath $changelogPage)
    $shown = if (Test-Path -LiteralPath $built) { ([regex]::Matches((Get-Content -LiteralPath $built -Raw), '<h2 id="\d')).Count } else { 0 }
    if ($shown -ne $released) { Add-Failure 'Changelog page' "${changelogPage}: $released released version(s) in CHANGELOG.md, $shown on the built page" }
}

# 3 and 5. Absolute links in every built page but the 404, and images in page content the lightbox does not wrap.
$absolute = [regex]::new('(?:href|src)="(/(?!/)[^"]*)"')
$image = [regex]::new('<img\b[^>]*>')
$wrapped = [regex]::new('<a\b[^>]*\bclass="[^"]*\bglightbox\b[^"]*"[^>]*>\s*<img\b[^>]*>')
foreach ($built in $builtPages) {
    $html = Get-Content -LiteralPath (Join-Path $site $built) -Raw
    if ($built -ne '404.html') {
        foreach ($link in @($absolute.Matches($html) | ForEach-Object { $_.Groups[1].Value } | Select-Object -Unique)) {
            Add-Failure 'Absolute links' "${built}: $link"
        }
    }
    foreach ($img in $image.Matches($wrapped.Replace((Get-Article $html), ''))) {
        if ($img.Value -match '\bclass="[^"]*\boff-glb\b') { continue }
        $src = [regex]::Match($img.Value, 'src="([^"]*)"').Groups[1].Value
        Add-Failure 'Image lightbox' "${built}: $src"
    }
}

# 4. Pages missing from the nav.
$nav = @(Get-ConfigBlock 'nav' | ForEach-Object { [regex]::Matches($_, '([^\s:''"]+\.md)\b') | ForEach-Object { $_.Groups[1].Value } })
foreach ($page in $pages) {
    if ($nav -notcontains $page) { Add-Failure 'Pages missing from the nav' $page }
}

if ($failures.Count) {
    foreach ($check in $failures.Keys) {
        Write-Host "`n${check}:" -ForegroundColor Red
        $failures[$check] | ForEach-Object { Write-Host "  $_" }
    }
    Write-Host "`nBuilt site checks FAILED. A generated diagram or changelog release missing means a build extension did not run: check that docs/extensions is on PYTHONPATH and the generator runs markdown_extensions (docs/CLAUDE.md, Build extensions). A link from the site root, a page missing from the nav or an image without the lightbox is fixed in the page's source or in mkdocs.yml." -ForegroundColor Red
    exit 1
}

Write-Host "Built site checks passed: $($pages.Count) page(s), $diagramCount generated diagram(s), changelog, links, nav and lightbox."
exit 0
