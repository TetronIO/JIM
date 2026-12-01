# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

#Requires -Modules Pester

<#
.SYNOPSIS
    Pester tests for scripts/Test-BuiltDocsSite.ps1.

.DESCRIPTION
    Each check runs against a small fixture: a docs folder, mkdocs.yml,
    CHANGELOG.md and a built site written under $TestDrive, so none of this
    depends on the live repository or on a generator being installed. Every
    check is shown passing on a good site and failing on the fault it exists to
    catch: a generator that skips the build extensions without saying so (#2415).
#>

BeforeAll {
    $script:ScriptPath = (Resolve-Path (Join-Path $PSScriptRoot '..' 'Test-BuiltDocsSite.ps1')).Path

    $script:Fence = @'
```jim-diagram
archetype: flow
title: T
desc: D
```
'@
    $script:Diagram = '<div class="jim-dg jim-dg-flow"><svg></svg><svg></svg></div>'

    # A built page in the shape both generators produce: the theme around an <article>.
    function New-BuiltPage([string]$Body, [string]$Head = '') {
        "<!doctype html><html><head>$Head</head><body><nav><a href=`"../`">Home</a></nav>" +
        "<article class=`"md-content__inner md-typeset`">$Body</article></body></html>"
    }

    # A fixture that passes every check; each test then breaks one thing.
    function New-Fixture {
        $root = Join-Path $TestDrive ([guid]::NewGuid().ToString('N'))
        $docs = Join-Path $root 'docs'
        $site = Join-Path $root 'site'
        New-Item -ItemType Directory -Force -Path (Join-Path $docs 'concepts'), (Join-Path $docs 'reference'),
            (Join-Path $docs 'extensions'), (Join-Path $site 'concepts' 'flow'), (Join-Path $site 'reference' 'changelog') | Out-Null

        Set-Content -LiteralPath (Join-Path $root 'mkdocs.yml') -Value @'
site_name: Fixture
exclude_docs: |
  CLAUDE.md
  extensions/
nav:
  - Home: index.md
  - Concepts:
      - concepts/index.md
      - Flow: concepts/flow.md
  - Changelog: reference/changelog.md
markdown_extensions:
  - jim_diagrams
'@
        Set-Content -LiteralPath (Join-Path $root 'CHANGELOG.md') -Value @'
# Changelog

## [Unreleased]

- Not shipped

## [1.1.0] - 2026-11-30

- Second

## [1.0.0] - 2026-11-20

- First
'@
        Set-Content -LiteralPath (Join-Path $docs 'index.md') -Value "# Home`n"
        Set-Content -LiteralPath (Join-Path $docs 'CLAUDE.md') -Value "# Not a page`n"
        Set-Content -LiteralPath (Join-Path $docs 'extensions' 'README.md') -Value "# Build code`n"
        Set-Content -LiteralPath (Join-Path $docs 'concepts' 'index.md') -Value "# Concepts`n`n$($script:Fence)"
        Set-Content -LiteralPath (Join-Path $docs 'concepts' 'flow.md') -Value "# Flow`n`n$($script:Fence)`nText.`n`n$($script:Fence)"
        Set-Content -LiteralPath (Join-Path $docs 'reference' 'changelog.md') -Value "# Changelog`n`n<!-- released-changelog -->`n"

        Set-Content -LiteralPath (Join-Path $site 'index.html') -Value (New-BuiltPage '<h1>Home</h1>')
        Set-Content -LiteralPath (Join-Path $site '404.html') -Value (New-BuiltPage '<h1>Not found</h1><a href="/">Home</a>')
        Set-Content -LiteralPath (Join-Path $site 'concepts' 'index.html') -Value (New-BuiltPage "<h1>Concepts</h1>$($script:Diagram)")
        Set-Content -LiteralPath (Join-Path $site 'concepts' 'flow' 'index.html') -Value (New-BuiltPage "<h1>Flow</h1>$($script:Diagram)<p>Text.</p>$($script:Diagram)")
        Set-Content -LiteralPath (Join-Path $site 'reference' 'changelog' 'index.html') -Value (New-BuiltPage (
            '<h1>Changelog</h1><h2 id="110-2026-11-30">1.1.0 - 2026-11-30</h2><h2 id="100-2026-11-20">1.0.0 - 2026-11-20</h2>'))

        [pscustomobject]@{ Root = $root; Docs = $docs; Site = $site }
    }

    function Invoke-Check($Fixture) {
        $output = pwsh -NoProfile -File $script:ScriptPath -SiteDir $Fixture.Site -DocsDir $Fixture.Docs `
            -ConfigPath (Join-Path $Fixture.Root 'mkdocs.yml') -ChangelogPath (Join-Path $Fixture.Root 'CHANGELOG.md') 2>&1
        [pscustomobject]@{ ExitCode = $LASTEXITCODE; Output = ($output -join "`n") }
    }
}

Describe 'Test-BuiltDocsSite' {

    It 'passes a site built with every extension' {
        $r = Invoke-Check (New-Fixture)
        $r.Output | Should -Match 'Built site checks passed'
        $r.ExitCode | Should -Be 0
    }

    Context 'generated diagrams' {
        It 'fails when a page''s specs were left unrendered, and names the page' {
            $f = New-Fixture
            Set-Content -LiteralPath (Join-Path $f.Site 'concepts' 'flow' 'index.html') -Value (New-BuiltPage (
                '<h1>Flow</h1><pre><code class="language-jim-diagram">archetype: flow</code></pre>'))
            $r = Invoke-Check $f
            $r.ExitCode | Should -Be 1
            $r.Output | Should -Match 'concepts/flow\.md: 2 jim-diagram spec\(s\), 0 rendered'
        }

        It 'fails when only some of a page''s specs were rendered' {
            $f = New-Fixture
            Set-Content -LiteralPath (Join-Path $f.Site 'concepts' 'flow' 'index.html') -Value (New-BuiltPage "<h1>Flow</h1>$($script:Diagram)")
            $r = Invoke-Check $f
            $r.ExitCode | Should -Be 1
            $r.Output | Should -Match 'concepts/flow\.md: 2 jim-diagram spec\(s\), 1 rendered'
        }

        It 'does not count a hand-drawn diagram in the generated-diagram wrapper' {
            # A concept SVG included with a snippet can sit in div.jim-dg.jim-dg-concept to share the styling.
            $f = New-Fixture
            Set-Content -LiteralPath (Join-Path $f.Site 'concepts' 'index.html') -Value (New-BuiltPage (
                "<h1>Concepts</h1>$($script:Diagram)<div class=`"jim-dg jim-dg-concept`"><svg></svg></div>"))
            (Invoke-Check $f).ExitCode | Should -Be 0
        }
    }

    Context 'changelog page' {
        It 'fails when the changelog page lists no releases' {
            $f = New-Fixture
            Set-Content -LiteralPath (Join-Path $f.Site 'reference' 'changelog' 'index.html') -Value (New-BuiltPage (
                '<h1>Changelog</h1><!-- released-changelog -->'))
            $r = Invoke-Check $f
            $r.ExitCode | Should -Be 1
            $r.Output | Should -Match '2 released version\(s\) in CHANGELOG\.md, 0 on the built page'
        }

        It 'fails when a release is missing from the page' {
            $f = New-Fixture
            Set-Content -LiteralPath (Join-Path $f.Site 'reference' 'changelog' 'index.html') -Value (New-BuiltPage (
                '<h1>Changelog</h1><h2 id="110-2026-11-30">1.1.0 - 2026-11-30</h2>'))
            (Invoke-Check $f).ExitCode | Should -Be 1
        }
    }

    Context 'absolute links' {
        It 'fails on a link written from the site root, and names the page and link' {
            $f = New-Fixture
            Set-Content -LiteralPath (Join-Path $f.Site 'concepts' 'index.html') -Value (New-BuiltPage (
                "<h1>Concepts</h1>$($script:Diagram)<a href=`"/api/`">API</a>"))
            $r = Invoke-Check $f
            $r.ExitCode | Should -Be 1
            $r.Output | Should -Match 'concepts/index\.html: /api/'
        }

        It 'allows the 404 page, which the theme writes from the site root, and protocol-relative links' {
            $f = New-Fixture
            Set-Content -LiteralPath (Join-Path $f.Site 'index.html') -Value (New-BuiltPage '<h1>Home</h1><img src="//cdn.example/x.png" class="off-glb">')
            (Invoke-Check $f).ExitCode | Should -Be 0
        }
    }

    Context 'pages missing from the nav' {
        It 'fails on a page that is not in the nav' {
            $f = New-Fixture
            Set-Content -LiteralPath (Join-Path $f.Docs 'concepts' 'orphan.md') -Value "# Orphan`n"
            $r = Invoke-Check $f
            $r.ExitCode | Should -Be 1
            $r.Output | Should -Match 'concepts/orphan\.md'
        }

        It 'skips files exclude_docs leaves out, by name and by folder' {
            # CLAUDE.md and extensions/README.md in the fixture are both excluded.
            (Invoke-Check (New-Fixture)).ExitCode | Should -Be 0
        }

        It 'skips pages listed under not_in_nav' {
            $f = New-Fixture
            Set-Content -LiteralPath (Join-Path $f.Docs 'concepts' 'orphan.md') -Value "# Orphan`n"
            Add-Content -LiteralPath (Join-Path $f.Root 'mkdocs.yml') -Value "not_in_nav: |`n  concepts/orphan.md"
            (Invoke-Check $f).ExitCode | Should -Be 0
        }
    }

    Context 'image lightbox' {
        It 'fails on a content image the lightbox does not wrap' {
            $f = New-Fixture
            Set-Content -LiteralPath (Join-Path $f.Site 'concepts' 'index.html') -Value (New-BuiltPage (
                "<h1>Concepts</h1>$($script:Diagram)<p><img src=`"../assets/a.png`" alt=`"A`"></p>"))
            $r = Invoke-Check $f
            $r.ExitCode | Should -Be 1
            $r.Output | Should -Match 'concepts/index\.html: \.\./assets/a\.png'
        }

        It 'passes a content image the lightbox wraps' {
            $f = New-Fixture
            Set-Content -LiteralPath (Join-Path $f.Site 'concepts' 'index.html') -Value (New-BuiltPage (
                "<h1>Concepts</h1>$($script:Diagram)<p><a class=`"glightbox`" href=`"../assets/a.png`"><img src=`"../assets/a.png`" alt=`"A`"></a></p>"))
            (Invoke-Check $f).ExitCode | Should -Be 0
        }

        It 'ignores images outside the page content and images opted out with off-glb' {
            $f = New-Fixture
            Set-Content -LiteralPath (Join-Path $f.Site 'index.html') -Value (
                (New-BuiltPage '<h1>Home</h1><img src="logo-inline.png" class="off-glb" alt="">') -replace '<nav>', '<nav><img src="logo.png" alt="JIM">')
            (Invoke-Check $f).ExitCode | Should -Be 0
        }
    }

    It 'reports every failing check in one run' {
        $f = New-Fixture
        Set-Content -LiteralPath (Join-Path $f.Docs 'concepts' 'orphan.md') -Value "# Orphan`n"
        Set-Content -LiteralPath (Join-Path $f.Site 'reference' 'changelog' 'index.html') -Value (New-BuiltPage '<h1>Changelog</h1>')
        $r = Invoke-Check $f
        $r.ExitCode | Should -Be 1
        $r.Output | Should -Match 'concepts/orphan\.md'
        $r.Output | Should -Match '0 on the built page'
    }
}
