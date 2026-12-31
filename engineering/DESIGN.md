---
name: JIM
description: >
  Design system for JIM (Junctional Identity Manager), a self-hosted
  identity lifecycle management platform by Tetron. Navy-o6 default theme.
colors:
  primary: "#6135d7"
  on-primary: "#ffffff"
  primary-lighten: "#614b9e"
  primary-darken: "#4e3b84"
  secondary: "#1e3a5f"
  on-secondary: "#ffffff"
  secondary-lighten: "#2a4e7a"
  secondary-darken: "#142a48"
  tertiary: "#85782b"
  success: "#2d7a3e"
  warning: "#b85a00"
  info: "#0076d3"
  error: "#c62828"
  background: "#f3f3f3"
  surface: "#ffffff"
  on-surface: "#121b29"
  on-surface-secondary: "#4a5568"
  on-surface-muted: "#7a8a9a"
  outline: "#b7bfca"
  brand-purple: "#5A45A2"
  brand-navy: "#1A2B45"
typography:
  display:
    fontFamily: Space Grotesk
    fontSize: 2.75rem
    fontWeight: 700
    letterSpacing: -0.02em
  h1:
    fontFamily: Space Grotesk
    fontSize: 2.25rem
    fontWeight: 700
    letterSpacing: -0.02em
  h2:
    fontFamily: IBM Plex Sans
    fontSize: 1.75rem
    fontWeight: 600
  h3:
    fontFamily: IBM Plex Sans
    fontSize: 1.375rem
    fontWeight: 600
  h4:
    fontFamily: IBM Plex Sans
    fontSize: 1.125rem
    fontWeight: 600
  h5:
    fontFamily: IBM Plex Sans
    fontSize: 1rem
    fontWeight: 600
  h6:
    fontFamily: IBM Plex Sans
    fontSize: 0.875rem
    fontWeight: 500
  body-lg:
    fontFamily: IBM Plex Sans
    fontSize: 1.125rem
    fontWeight: 400
    lineHeight: 1.6
  body-md:
    fontFamily: IBM Plex Sans
    fontSize: 1rem
    fontWeight: 400
    lineHeight: 1.5
  body-sm:
    fontFamily: IBM Plex Sans
    fontSize: 0.875rem
    fontWeight: 400
    lineHeight: 1.5
  label:
    fontFamily: IBM Plex Sans
    fontSize: 0.75rem
    fontWeight: 400
  code:
    fontFamily: IBM Plex Mono
    fontSize: 0.875rem
    fontWeight: 400
    lineHeight: 1.6
  code-sm:
    fontFamily: IBM Plex Mono
    fontSize: 0.75rem
    fontWeight: 400
rounded:
  sm: 4px
  md: 8px
  lg: 12px
  xl: 16px
  full: 9999px
spacing:
  xs: 4px
  sm: 8px
  md: 16px
  lg: 24px
  xl: 32px
  xxl: 48px
components:
  button-primary:
    backgroundColor: "{colors.primary}"
    textColor: "{colors.on-primary}"
    rounded: "{rounded.sm}"
    padding: 12px
    typography: "{typography.body-md}"
  button-primary-hover:
    backgroundColor: "{colors.primary-darken}"
    textColor: "{colors.on-primary}"
  button-secondary:
    backgroundColor: "{colors.secondary}"
    textColor: "{colors.on-secondary}"
    rounded: "{rounded.sm}"
    padding: 12px
    typography: "{typography.body-md}"
  button-secondary-hover:
    backgroundColor: "{colors.secondary-darken}"
    textColor: "{colors.on-secondary}"
  button-default:
    backgroundColor: "{colors.surface}"
    textColor: "{colors.on-surface}"
    rounded: "{rounded.sm}"
    padding: 12px
  card:
    backgroundColor: "{colors.surface}"
    textColor: "{colors.on-surface}"
    rounded: "{rounded.sm}"
    padding: 16px
  chip-mv:
    backgroundColor: "#6135D729"
    textColor: "{colors.primary-darken}"
    rounded: "{rounded.full}"
    padding: 8px
  chip-cs:
    backgroundColor: "#1E3A5F29"
    textColor: "{colors.secondary-darken}"
    rounded: "{rounded.full}"
    padding: 8px
  nav-sidebar:
    backgroundColor: "{colors.surface}"
    textColor: "{colors.on-surface-secondary}"
    width: 240px
  nav-sidebar-active:
    textColor: "{colors.primary}"
  table-header:
    backgroundColor: "{colors.background}"
    textColor: "{colors.on-surface}"
    typography: "{typography.body-sm}"
  alert-success:
    backgroundColor: "{colors.success}"
    textColor: "{colors.on-primary}"
    rounded: "{rounded.sm}"
  alert-warning:
    backgroundColor: "{colors.warning}"
    textColor: "{colors.on-primary}"
    rounded: "{rounded.sm}"
  alert-error:
    backgroundColor: "{colors.error}"
    textColor: "{colors.on-primary}"
    rounded: "{rounded.sm}"
  alert-info:
    backgroundColor: "{colors.info}"
    textColor: "{colors.on-primary}"
    rounded: "{rounded.sm}"
  chip-mv-prefix:
    backgroundColor: "#FFFFFF00"
    textColor: "{colors.primary-lighten}"
    rounded: "{rounded.sm}"
  chip-cs-prefix:
    backgroundColor: "#FFFFFF00"
    textColor: "{colors.secondary-lighten}"
    rounded: "{rounded.sm}"
  input-field:
    backgroundColor: "{colors.surface}"
    textColor: "{colors.on-surface}"
    rounded: "{rounded.sm}"
    padding: 12px
  input-field-placeholder:
    textColor: "{colors.on-surface-muted}"
  divider:
    backgroundColor: "{colors.outline}"
    height: 1px
---

## Overview

JIM is a self-hosted, container-native identity lifecycle management platform. The UI is built with Blazor Server and MudBlazor. The visual identity communicates precision, trust, and technical sophistication for an audience of CISOs, IAM architects, and identity practitioners.

The default portal theme is **navy-o6**, a paired light/dark palette built around a deep purple primary. The design system is deliberately flat: cards use subtle background shifts rather than shadows, surfaces stay close in value, and the purple accent is reserved for interactive elements. Air-gapped deployments require all assets (fonts, icons) to be self-hosted; no external CDN dependencies in the portal.

The global default border radius is set to **4px** (`rounded.sm`) via `MudTheme.LayoutProperties.DefaultBorderRadius` in `MainLayout.razor`. The `rounded.md`, `rounded.lg`, and `rounded.xl` tokens above exist for one-off cases where a softer corner is needed; the bulk of buttons, cards, inputs, and alerts use the 4px default.

## Colors

The navy-o6 palette uses semantic tokens mapped through MudBlazor's `--mud-palette-*` CSS custom properties. The YAML above documents the **light mode** values. Dark mode values are listed below.

### Dark mode (navy-o6-dark)

| Token | Dark value |
|---|---|
| primary | `#764ce8` |
| on-primary | `#ffffff` |
| secondary | `#95a6bb` |
| on-secondary | `#0a1018` |
| tertiary | `#c4ba7f` |
| success | `#66d96e` |
| warning | `#ffb74d` |
| info | `#64b5f6` |
| error | `#ff8a80` |
| background | `#051526` |
| surface | `#0d1e30` |
| on-surface | `#e0e4ea` |
| on-surface-secondary | `#8a9eb4` |
| outline | `#243a52` |

### Semantic colour roles in causality visualisations

- **Primary**: Metaverse-side concepts. MV badge, MV chip-type labels (`.jim-mv-chip-prefix` maps to `primary-lighten`).
- **Secondary**: Connected-system-side concepts. CS avatar chips, attribute-flow outcome chips, operation chips, CS chip-type labels (`.jim-cs-chip-prefix` maps to `secondary-lighten`).
- **Tertiary**: Not used in causality views; reserved for accents elsewhere.

On hover, `Color.Primary` avatars darken to `--mud-palette-primary-darken` for contrast against the primary chip background. Chip-prefix classes flip to `primary-text` inside `.jim-chip-link:hover`.

### Surface nesting

A surface drawn inside another surface steps away from its parent by a small, even amount: **darker in light mode, lighter in dark mode**, so nesting always reads as recession from the page and elevation towards the viewer. Two levels are enough for anything JIM draws; a third means the layout, not the palette, needs rethinking.

| Level | On the page | Inside a dialog |
|---|---|---|
| Base | `--mud-palette-surface` | `--jim-dialog-surface` |
| Nested once | `--jim-inner-surface` | `--jim-dialog-inner-surface` |

Applied automatically: `html[lang] .mud-dialog .mud-paper-outlined` paints every outlined paper inside a dialog with `--jim-dialog-inner-surface`, so a `<MudPaper Outlined>` in a dialog is already correct and needs no background of its own. A third level (the remediation guidance inside the Set Password results list) falls to `--mud-palette-background-grey`, which every theme defines as a small alpha over whatever sits beneath it, so it composites correctly at any depth.

Two rules keep the ladder honest, and navy-o6-light broke both before they were written down:

- **Keep the step small and even.** Roughly 6-8 units of 8-bit grey between levels. Every light theme here sits in that band; navy-o6-light stepped a full 12 and read as oppressive.
- **Never reuse `--mud-palette-background` as a nested surface.** That is the colour of the page the dialog floats *above*. Painting a panel inside an elevated dialog with it makes the panel read as a hole punched through the dialog rather than a recess within it, which is exactly what `--jim-dialog-inner-surface: #f3f3f3` did against a `#ffffff` dialog.

### Transparent variants

Use `color-mix(in srgb, var(--mud-palette-*) X%, transparent)` for transparent colour variants. Do not use the `rgba(var(--*-rgb), α)` pattern. The `-rgb` triplet custom properties exist in theme files only for MudBlazor's internal use (hover, ripple, focus on built-in components); never reference them from JIM's own CSS.

### Brand colours vs theme colours

The brand purple (`#5A45A2`) and brand navy (`#1A2B45`) are the root identity colours used on the docs site, in marketing, and in the brand guide PDF. The portal primary tokens (`#6135d7` / `#764ce8`) are tuned for interactive UI on their respective backgrounds. Agents generating portal UI should use the `--mud-palette-*` tokens. Agents generating marketing or docs content should use the brand values.

### Alternate themes

Five additional theme pairs exist alongside navy-o6 (`black`, `blended-nav`, `future-minimal`, `navy-o5`, `purple`), giving six total light/dark theme pairs. They follow the same semantic token structure with different hue choices. Theme files live at `src/JIM.Web/wwwroot/css/themes/`. Navy-o6 is the default (set in `Program.cs`) and the only theme documented in detail here.

## Typography

JIM uses a three-tier type system. Each typeface has a defined role; do not mix them outside these roles.

### IBM Plex Sans (primary)

Body text, UI controls, navigation, list items, table content, and heading levels H2 to H6. The default voice everywhere except code and the display-accent layer. Designed by IBM, SIL Open Font License 1.1. Sharper character disambiguation (1/l/I, 0/O) than many grotesques, which matters where GUIDs, DNs, and command snippets appear.

Self-hosted in the portal at `wwwroot/fonts/ibm-plex-sans/`. Loaded via Google Fonts on the docs site as the variable font, so docs body text sits at weight 450 (IBM's text weight; 400 reads faint on screen), with bold at 600, at 16px on every screen width (Material's root-size growth above 1600px is pinned off) and a line height of 1.65.

### IBM Plex Mono (technical)

Code blocks, inline code, GUIDs, DNs, command snippets, file paths, log excerpts. Never in marketing headings or running prose.

Self-hosted in the portal at `wwwroot/fonts/ibm-plex-mono/`. Loaded via Google Fonts on the docs site.

### Space Grotesk (display accent)

Used sparingly for hero titles, the portal sidebar wordmark, and publication-style surfaces. Its tech-leaning character (mono-derived a, g, numerals) anchors the brand mark without committing to a full display serif.

**Where to use:** docs site hero title and header bar, portal sidebar "JIM" wordmark (SemiBold 600, letter-spacing -0.02em, top offset 2px for optical alignment), marketing landing-page hero copy, conference slide title slides, whitepaper covers.

**Where not to use:** body text, sub-headings (H2 to H6), tables, UI controls, or marketing prose. Overuse tips the brand from "considered modern" toward "developer-tool studio".

Self-hosted in the portal at `wwwroot/fonts/space-grotesk/`. Loaded from Google Fonts on the docs site, in the same request as the Plex faces (`docs/overrides/main.html`).

### Heading weight corrections

MudBlazor 9 ships H5 at weight 400 and H6 at weight 500, creating a visual inversion. JIM overrides H5 to 600 and pins H6 at 500 in `MainLayout.razor`. Material for MkDocs ships H1 at weight 300 with a lightened colour; JIM pins all heading colours to `--md-default-fg-color` and steps weights H1 400, H2/H3/H4 500 in `custom.css`.

### Sub-headings

A sub-heading is never smaller than the text it heads: weight sets it apart, and a smaller heading reads as a caption for the line above it. Over body text (14px) that is `Typo.subtitle1` at weight 600; `Typo.subtitle2` (13px) heads only text of its own size or smaller (`Typo.body2`, a dense list). The sections of a connection's detail on the Metaverse Object's Connections tab ("How it joined", "Scoping") are the worked example.

### Fallback stacks

- **Body:** IBM Plex Sans, -apple-system, Segoe UI, sans-serif
- **Display:** Space Grotesk, IBM Plex Sans, -apple-system, sans-serif
- **Mono:** IBM Plex Mono, Consolas, Courier New, monospace

Space Grotesk cascades to Plex Sans on failure, preserving design system coherence.

## Layout

The portal uses a fixed sidebar (240px, MudBlazor's `DrawerVariant.Mini` default) with a main content area. The sidebar contains the logo plus wordmark, navigation tree, and footer links. Content surfaces use an 8px grid aligned with MudBlazor's default spacing scale.

Cards and elevated surfaces use subtle background shifts between `background` and `surface` tokens. No drop shadows on cards or data tables; the design is deliberately flat. Grid-card hover lightens the border rather than adding a shadow.

### Spacing

Vertical gaps are chosen by **role**, never by size and never by matching a neighbouring page. Three roles cover the portal; each is a token on `:root` in `site.css`, drawn from the spacing scale above.

| Role | Token | Size | Separates |
|------|-------|------|-----------|
| Section | `--jim-space-section` | 24px (`lg`) | Independent blocks: a tab bar and the first block below it, an introduction, a filter bar, a table, a panel, two panels side by side |
| Field | `--jim-space-field` | 16px (`md`) | The fields of one form or group |
| Caption | `--jim-space-caption` | 8px (`sm`) | A control or block and the helper text that describes it |

**How they are applied: by components, not by margins.**

- `<SectionStack>` lays out the blocks of a page, tab, panel or dialog one section gap apart. Its children's own vertical margins are neutralised, so a utility class left on a child, or a component's built-in margin, cannot change the gap. A heading (`Typo.h4` to `h6`) keeps the section gap above it and sits one caption gap above the block it heads, so the two read as one group set apart from the content before; the stack does this, the page does nothing. A `MudGrid` inside a stack is wrapped in a plain `<div>`, so the grid's own negative margins survive.
- Inside a panel (`MudPaper`) or a dialog, a `<SectionStack>`'s gap is the field gap (16px), not the section gap: the panel's edge already sets its content apart, and 24px inside it read as loose. `site.css` redefines the token there, so the page does nothing.
- `<FieldStack>` lays out the fields of one form or group one field gap apart, on the same terms.
- `<SectionCaption>` placed straight after a block inside a `<SectionStack>` or a field inside a `<FieldStack>` sits one caption gap below it, so it reads as part of that block. To keep a caption's own typography (a `Typo.caption` line), give its `MudText` the `jim-section-caption` class instead; the gap is the same.
- The lines of one block that are not an alert (a value and the note under it, a heading line and the sentence after it, the lines of a table cell) sit half a caption gap (4px) apart in an element with the `jim-line-stack` class.
- The page shell needs nothing: `site.css` tops a page's breadcrumbs (`Class="ps-0"`) up to the section gap, so the page's first block, a `<SectionStack>` of the page's body, carries no margin of its own. The icon before a page title takes the `jim-title-icon` class, which aligns it within the title's line.
- A tab bar's panels take `TabPanelsClass="pt-6"` (the section gap) when their content is a `<SectionStack>`.
- The lines of one message inside an alert (a heading line and the sentences under it) sit half a caption gap (4px) apart, set as a `gap` on a flex column wrapping them, never as a margin on each line. They are one block, so they sit closer than a caption does to the block it describes. `.jim-effect-lines` in `site.css` is the worked example.
- Separate messages in one alert (an Activity's warnings, one paragraph each) sit a caption gap (8px) apart, as a `gap` on a flex column wrapping them: wider than the lines of one message, because each is a message of its own. `.jim-alert-paragraphs` in `site.css` is the worked example. They are set at the body weight; the heavier weight is for a heading line, and a stack of paragraphs set in it reads as a block of shouting.

**Options with help.** A list of tick boxes or radio buttons where each carries a sentence of help (the choices in a confirmation dialog) is an `<OptionStack>`, and each option's help an `<OptionHelp>` placed straight after its control. A tick box or radio is a 42px box around a 24px line of label, so it brings 9px of its own above and below, and a margin added on top of that reads as a hole in the list. The options therefore stack with nothing added between them: the control's own padding is the gap from one option's help to the next option's label. The help is pulled up a caption gap into its own option's padding, so it sits visibly closer to its label than to the option after it, and lines up with the label, not the box. Anything else that belongs to one option (a field it reveals, a warning) goes under its help in an element with the `jim-option-detail` class, a caption gap below. The Delete Synchronisation Rule and Clear Connector Space dialogs are the worked examples.

**Enforced.** `VerticalSpacingConventionTests` (`test/JIM.Web.Tests/Spacing/`) counts the vertical margin utilities (`mt-`, `mb-`, `my-`, `ma-`, non-zero) placed by hand in every `.razor` file against a baseline that may only fall. A new file starts at zero. A genuine exception carries a `spacing: exempt - <why>` comment on its line or one of the two above.

**Migration** ([#3095](https://github.com/TetronIO/JIM/issues/3095)) is complete: every portal page is laid out with the stacks, and the baseline is empty, so any hand-placed vertical margin fails the build. The Schema page's three tabs are the worked example.

### Docs site

The MkDocs Material docs site uses a standard two-column layout (nav plus content). Table and admonition body text is set at 0.72rem (up from Material's 0.64rem default). Default Material hover shadow on cards is removed for a flatter look consistent with the portal.

The header is a neutral surface in both themes: `#f3f3f3` in light mode and the navy surface `#0d1e30` in dark, each separated from the page by a hairline. Brand purple fills only the home page hero, and both themes light it the same way: a radial glow from the top centre. In light mode the glow sits over a vertical brand-purple gradient (`#4f3c9c` to `#3b2b80`), and a faint lavender band (`#f3f0fb` fading to white) carries the purple into the page behind the system diagram. In dark mode it is purple light rising from the header into the navy page (a radial glow over a gradient from `#0d1e30` to `#051526`), so the hero has no hard edge and no violet surface sits against the navy. Grid cards are white with a cool hairline (`#e4e1ec`) in light mode and the navy surface in dark, so the icon tiles read cleanly in both.

Readers choose the content width with a header toggle: the reading width by default, or the full window, which everything fills, text included. Table columns can be resized by dragging the header cell's right edge. Both are described in `docs/CLAUDE.md` > Reader layout controls.

Icons are Material Design Icons, never emoji (STY-1 in `DOCUMENTATION_STANDARD.md`). An icon opening an H2 (every H2 on every page has one; no lower heading does) or a grid card is drawn as a 4px-radius tile tinted with brand purple; table status marks use the success, error and warning colours.

## Components

### Buttons

Primary buttons use `primary` background with `on-primary` text, 4px corners (the global `DefaultBorderRadius`). Default-colour buttons are filled with a face just off the theme's surface, the default text colour and a 1px border from the theme's lines (`site.css`, "The Default-colour filled button"), so the theme decides how they look and a disabled button, which has no border, never resembles one. Hover state darkens to `primary-darken` on a primary button, and tints the face on a default one.

**Colour says what a button does.** `primary` is the page's main action, `error` and `warning` are dangerous ones, and every other action takes the default colour. An ordinary action is filled in the default colour, and a text button is the least of them.

- **A view has at most one filled `primary` button, and a `primary` button is always filled.** A view is a page as it is seen at once, or a dialog. Its main action is the one filled `primary` button: the Details tab's **Save Changes**. A page with no main action (a Connected System Object, a Metaverse Object) has no `primary` button at all.
- **Every other action is filled in the default colour,** or a text button where it is lesser still. The Full Synchronisation preview's **Run Full Synchronisation** sits above the Details tab's **Save Changes** as a default-colour button, and a Connected System Object's **Preview Sync** and **Set Password** are a pair of them. Outlined is kept for a dangerous action on a page.
- **The colours with no button meaning stay off buttons.** `secondary` means the Connected System side in JIM's chips, and `info` and `success` belong to alerts, whose buttons take the alert's colour (see below).
- **A destructive action** on a page (**Delete Connected System**, **Delete All Objects**, **Cancel Execution**) is outlined in `error`. It is filled in `error` only as the confirming button of its own dialog, where it is that dialog's one filled button.
- **In a dialog, the one `primary` (or confirming `error`) button is the recommended way out,** which is not always the one that does the most. On the out-of-date preview dialog it is **Preview again**, with **Run anyway** in the default colour and **Cancel** as text.
- **An action repeated on every row of a table** (**View**, **Preview Sync**, **Explore**) is a text button in `primary`. It is the one exception to the colour rule, because a row action reads and behaves as a link, and links are `primary` throughout the portal; as a button, it would turn a long list into a column of boxes.
- **Choosing between views or sibling pages** (Connected Systems and Connectors, the Metaverse Object's Form, Tabs and Inspect) is a segmented control, not a button group with the chosen option filled: the choice is a state, not an action.
- Outside the rule: buttons inside alerts, which follow the paragraph below, and the small icon buttons that act on one item in a list or table.

In the portal a build check (`ButtonEmphasisConventionTests`) holds every component to what one file can show: no filled button in a colour with no button meaning, no outlined button in the default colour, no `primary` button that is not filled (bar a text button on a table row), no outlined or text button in a colour with no button meaning, no filled destructive button outside a dialog's actions, no more than one `primary`, `error` or `warning` filled button showing in a dialog's actions, no filled button on a table row, and no filled button group. "One filled button per page" spans several components, so that half is for review.

A button inside an alert is filled in the alert's severity colour (`warning` on a warning, `error` on an error, and so on), never `primary`, so the action reads as part of the message it answers. A lesser action beside it is a text button in the alert's colour. In the portal this is the `<AlertButton>` component, enforced by a build check; see `src/JIM.Web/CLAUDE.md` > Alerts.

### Chips

Metaverse text-chips render as a 16% tint of `primary` over the surface, with `primary-darken` text. Connected-system text-chips render as a 16% tint of `secondary`, with `secondary-darken` text. Both use `rounded.full` for pill shape. The chip-type prefix labels (`.jim-mv-chip-prefix`, `.jim-cs-chip-prefix`) sit inside chips as tinted text drawn from the `-lighten` variants of each colour, providing a softer accent against the tinted chip body.

### Tooltips

A tooltip says something its element does not: the date behind "2 hours ago", what an abbreviation or icon means, why a control is disabled. One that repeats the text it is on is noise, so an object chip or a one-line value has none while all of its text is showing. When that text is clipped, or a crowded list hides it, the full text appears on hover, so nothing becomes unreachable. In the portal this is `jimRedundantTitles` working on the element's `title`; see `src/JIM.Web/CLAUDE.md` > Tooltips.

### Values and names in running text

A value or name placed into a sentence (an attribute value, an attribute or object name, a column, a setting) is shown as inline code: the `jim-code-inline` pill, in IBM Plex Mono on a light tint. The pill marks where the value starts and ends, so the sentence puts no quotes around it; a value can itself contain quotes, spaces or punctuation, and quotes around it make it ambiguous. This covers confirmation dialogs, snackbars and explanatory text, a scoping criterion written out as a sentence among them (`<ExplanationSegments>`). It does not cover a value in an input, a table cell of its own or an attribute display, which show the value plainly (monospace where it is code-like, `jim-text-code`).

On a filled coloured surface (a snackbar) the pill takes a translucent white tint and the surface's text colour, so its edges stay visible on every severity colour.

A list of values shown inline (the values each source supplies, in the attribute inspector) puts each in its own pill rather than joining them with commas, since a value can hold a comma or a space. The attribute inspector's history does the same for each change's value, beside its chip. An object's current values, one to a line, stay plain.

In the portal, compose such a message with `InlineCode.Format(template, values...)` (`src/JIM.Web/Localisation/InlineCode.cs`), which encodes each value and returns markup for a dialog's `MarkupMessage` or a snackbar; never build the `<code>` element into a markup string by hand. In Razor markup, `<code class="jim-code-inline">@value</code>` is fine, since Razor encodes the value. The text's placeholders carry no quotes, in every language. A dialog title cannot hold markup, so a name in a title keeps its quotes. Messages the application layer produces for the REST API and PowerShell are plain text, so they keep theirs too.

### Cards

Cards use `surface` background with 4px corners (the global `DefaultBorderRadius`) and `outline` border. No box-shadow. Hover state lightens the border colour.

### Navigation

Sidebar uses `surface` background. Active nav item indicated by `primary` colour on text and left border accent. Inactive items use `on-surface-secondary`.

### Data tables

Header row uses `background` token. Row content uses `body-sm` typography. Alternating row shading with surface/background tokens. No row hover shadow.

**Yes and No.** A column of yes-or-no facts (Built-in, In use, Default) shows **Yes** at weight 600 in the row's text colour and **No** at the normal weight in `on-surface-secondary`, so the eye finds each Yes without reading every cell. Weight and lightness carry the difference, not hue, so it survives colour blindness and every theme.

- **No green or red.** These facts are neither good nor bad: a Connector that is not built in is not a fault. Colour is added only where Yes is itself a problem, as a warning icon beside it or a warning chip around it.
- **No dash for No.** The low-lighted hyphen means "no value", which is a different answer.
- A state an administrator can change in the row (Enabled) is a switch, not a Yes or No.

In the portal this is the `<YesNoValue>` component, enforced by a build check; see `src/JIM.Web/CLAUDE.md` > Yes and No in tables.

### Slide-in detail panel

A row that opens in full without leaving its list opens in a panel over the page's right-hand edge: Operations history, Logs and Object Changes.

- **One pattern.** `<MudOverlay DarkBackground="true" AutoClose="true" ZIndex="1250" />` and a fixed `div` at z-index 1300 on `--mud-palette-surface`, never a `MudDrawer`. The dimmed page is what sets the panel apart in dark mode, where the two surfaces are nearly the same colour.
- **Closing.** A cross (`Icons.Material.Filled.Close`) at the top right, or a click on the dimmed page. Object Changes also closes with Esc and is `inert` while closed, so its links cannot take keyboard focus off screen; a new panel does the same.
- **It starts at `top: var(--jim-status-bar-height)`,** as "Status bar" below requires; starting any higher hides its heading and its cross.
- **Width:** 500px for a summary (Operations), 700px where it holds a table of values or a log entry; at most 90vw.
- **A large attribute gets its own table at the panel's full width,** under the attribute's name, never nested in a cell of the attribute table.

### Notifications

A notification is the short message that confirms what just happened in answer to something the administrator did: a save, a queued run, a refusal. In the portal it is MudBlazor's snackbar (`ISnackbar.Add`), and one configuration serves every page.

- **Position:** bottom centre of the window (`SnackbarConfiguration.PositionClass` in `Program.cs`). Never per call, and never a corner: a page's actions sit at different edges, and one fixed place is where the eye learns to look.
- **Look:** MudBlazor's filled snackbar in the severity colour, with the severity's icon. No custom styling; the one JIM rule on top is the inline-code pill (see "Values and names in running text").
- **Severity says what happened:**

  | Severity | Use it when |
  |---|---|
  | `Success` | The action was done, or queued to be done |
  | `Info` | Something neutral the administrator should know, with nothing to put right |
  | `Warning` | The action went ahead, with something to check; or it was not done for a reason they can fix |
  | `Error` | The action failed |

  `Normal` is not used.
- **Wording:** one or two sentences saying what happened, in the past tense or as a state ("Schedule enabled", "Synchronisation Rule deletion queued: recalling values from 642 Metaverse Objects"). Name the object. The text comes from a resource file like all portal text.
- **At most one action,** set with `config.Action`, and only to go to where the result lives (**View Activity**). A notification never asks a question and never carries the only route to something.
- **It goes away on its own.** Set `RequireInteraction` only for a failure whose message the administrator must read before continuing, as the schema refresh does.

**A notification or an alert?** A notification reports an event and then leaves. An alert (`MudAlert`) describes a state that is still true, and stays on the page until it stops being true. If the administrator would need the message again after looking away, it is an alert, or part of the page, not a notification. "Schedule enabled" is a notification; "Synchronisation is paused" is not. The same goes for anything that must be acted on: a decision belongs in a dialog, and a standing condition in an alert with its `<AlertButton>`.

### Status bar

The bar fixed across the top of every page (`Shared/SynchronisationStatusBar.razor`, rendered by `MainLayout`). It was the instance name; for an administrator it is also the control for synchronisation itself (#1619): it says whether synchronisation is on or paused, on whatever page they are on, and offers the one action that changes it. What it shows is decided by `SynchronisationStatusBarDisplay`, so the states are tested without rendering.

| State | Who sees it | Look |
|---|---|---|
| Instance name | Everyone who is not an administrator, when a name is set | The slim bar, `--jim-status-bar-name-height` (28px), the name centred |
| On | Administrators, always, name or no name | Neutral, in the instance bar's colours (not an alert); `--jim-status-bar-admin-height` (40px); a **Pause** button |
| Paused, finishing | Administrators | A `Warning` alert, `role="status"`, 40px, saying how many runs are finishing (and the Schedule and its step, where one is mid-run); a **Resume** button |
| Paused, nothing running | Administrators | The same, ending "Nothing is running."; a **Resume** button |
| Paused past its warn-after period | Administrators | An `Error` alert, `role="alert"`, so a screen reader announces the escalation; says how long and how many Schedule runs were skipped; a **Resume** button |

- **Two heights, no others.** The name bar is 28px; every administrator state is 40px, so the layout does not move as the state changes between on and paused. `--jim-status-bar-height` takes one of the two (or `0px` when there is no bar).
- **One line, left to right: instance name (when configured), status text, one button at the right.** The text truncates (the reason's full text is the tooltip); the height is fixed so everything laid out beneath the bar can rely on it. Do not let it wrap.
- **The state leads the status text: a small dot, then the words naming the state.** The dot is the `success` colour while on, `warning` while paused and `error` once the pause has escalated; While paused, the state is the news: "Synchronisation paused" (with how long, once escalated) is bold, and each translation marks its own words with a `strong` element in the sentence. While on, it is the ordinary case, so "Synchronisation on" is ordinary weight and the running work takes the bold (below). The rest is ordinary weight, except the count of runs still finishing, which is the one thing that says it is not yet safe to change anything. "Nothing is running." is the ordinary case and reads as ordinary text.
- **One line colour per state.** Every state has a 1px bottom border, and the rule between the instance name and the status is that same colour (`--jim-sync-status-bar-line`): the divider colour while on, the severity colour mixed 40% over the page background while paused. Never the text colour, which made the rule the strongest mark on the bar.
- **One button per state.** On has **Pause**, an ordinary filled default-colour button (nothing is wrong, so the On bar is not an alert and takes no `<AlertButton>`); each paused state has **Resume**, an `<AlertButton>` in the severity's colour. There is no second button; the pause's Activity is reached from the Operations page.
- **On is a row of segments, not a sentence:** the state; a rule; the running work, its Connected System in bold (the one bold thing on the bar) and its Run Profile beside it; its progress, a 72px `info` bar and the percentage, only when the run counts objects; "and n more"; and at the far end "Next: {name} at {time} ({relative})" (left out when none is due). Segments are labels, so they take no full stop. Everything but the state and the running work is `text-secondary`. Work that is not a Run Profile shows its own name alone, work still waiting is led by "Queued:", and with no work under way the segment reads "Nothing running". When room runs short the next Schedule gives way first, then the running work's name.
- **The button is the compact 24px a table row's buttons take,** Pause and Resume alike, which leaves about 8px above and below it in the 40px bar. 24px is the smallest target WCAG 2.2 AA allows: for more room, change the bar's height, not the button's.
- **The pausing administrator's name links to their Metaverse Object** when a person paused it; an API key's name is plain text.
- **Under a dialog, like the rest of the page.** The bar sits one layer below a dialog's dimmed layer, so an open dialog dims it and its button cannot be used until the dialog closes. A dialog is modal: nothing behind it is live, the bar included. A dialog that should offer the pause carries its own offer (`<PauseSynchronisationOffer>` or `<PauseSynchronisationPanel>`).
- **The button never leaves the page.** On a narrow window the status text gives way with an ellipsis and the button holds its place; a paused bar whose **Resume** has been pushed off the edge cannot be acted on.
- **Opaque and square.** The bar is fixed above a page that scrolls beneath it, so a paused bar's wash is the severity colour mixed over the page background, not over transparent as an alert on the page is; and it runs edge to edge, so it takes no corner radius.
- **The reason is the administrator's own sentence.** Wherever a pause's reason runs into the portal's own text (the bar, `<PausedRunNotice>`), write it through `PauseReasonText.AsSentence`, which closes it only when it does not already end its sentence; never put a full stop after it in a template.
- **One variable owns the height.** The bar tells `MainLayout` what it shows whenever that differs from what it last said, including on its first render (the layout starts out assuming no bar). `MainLayout` sets `--jim-status-bar-height` on a wrapper to the name or the administrator height. The drawer, its container and every slide-in panel (`.jim-log-panel`, `.jim-activity-panel`, `.jim-object-change-panel`) start at `top: var(--jim-status-bar-height)`; a new fixed or sliding surface does the same, never a literal `28px`.
- **Non-administrators are told nothing about synchronisation.** They see the instance name, or no bar when there is none; the state is not read for them, and only administrators cost the queue read behind "what is running".
- **Fresh without polling the world.** It re-reads on a state-change notification and on a run starting or finishing, and polls every 15 seconds only while real time is unavailable. The one exception is progress, which raises no notification the bar listens to (it would be one per batch, on every open page): while a run is being processed with synchronisation on, it re-reads every 5 seconds. A notification is a hint, never the data. A failed read is logged and the last state stands.

### Starting work while paused

Anything that starts synchronisation work from the portal (the Queue Run Profile dialog, the Full Synchronisation preview's run, a Schedule's Run now) asks `PausedRunConfirmation` first, so all three say the same thing through `<PausedRunNotice>`: an `Info` alert when the administrator paused it themselves (the run starts now and synchronisation stays paused; the button keeps its ordinary label), a `Warning` alert naming who paused it and why when anyone else (another administrator, an API key) did (the button reads **Queue while paused**). Confirming sets `RunWhilePaused`. An administrator's own pause needs no extra confirmation to run (the Full Synchronisation preview queues straight away and says so in an information snackbar); overriding someone else's always asks. A surface with no dialog of its own uses `PausedRunConfirmationDialog`, which takes the confirm label from the caller for the own-pause case. A new place that starts work uses the same class, never its own check.

### Offering a pause before a change

Where an administrator is about to save something that changes what the next synchronisation does (the Synchronisation Rule editor, the Matching tab, the Simple/Advanced switch's dialog), a `<PauseSynchronisationPanel>` sits directly above the save button, one section gap from it. Its host says only whether such a change is pending, what reason to prefill and which wording fits (one change, several, or the mode switch); the panel reads the state itself, through the same `SynchronisationStateSnapshot` as the bar, and follows it live. `PauseSynchronisationPanelDisplay` decides its three states:

- **On, with a change pending**: an `Info` alert saying the change takes effect at the next synchronisation and when the next Schedule is due, with one `<AlertButton>`, **Pause Synchronisation**, which opens the Pause dialog with the reason prefilled and saves nothing. With no change pending the panel is not there.
- **Paused, runs still finishing**: a `Warning` alert naming the next run that would use the change.
- **Paused, nothing running**: an `Info` alert saying it is safe. While paused the panel always shows.

The host calls the panel's `ConfirmSaveAsync` before it saves. It answers at once unless runs are still finishing, when it shows the one shared confirmation (`RunsStillFinishingDialog`): the runs, and **Save anyway** or **Keep editing**. Keep editing is the Primary button, because saving is what the dialog warns against.

A destructive dialog that queues or deletes at once (Delete All Objects, deleting a Synchronisation Rule) offers the pause as an option instead, through `<PauseSynchronisationOffer>` and its `PauseOfferChoice`: a tick box with its help and reason under its label, shown only while synchronisation is on. The confirm button says "Pause and ..." while it is ticked and is disabled without a reason. A new surface of either kind uses these components, never its own read of the state.

### Unsaved changes

A surface that edits several things at once holds its edits as staged until the administrator saves them; nothing reaches the application layer on the way. The Matching tab is the worked example (`ConnectedSystemObjectMatchingTab.razor`), with the Scope tab bar and `Shared/AttributePriorityList.razor` before it.

- **A save bar** sits below the edited content (`jim-save-bar`). It holds a status line, "No unsaved changes" or a count of what is staged; **Reset** as a text button; any preview, such as **Preview Impact**, as a filled default-colour button; and the one primary **Save Changes**. All three buttons are disabled while nothing is staged.
- **Reset** puts the stored values back without asking; the edits it discards were never saved, and the administrator can make them again.
- **A dot on each tab holding unsaved changes** (`BadgeDot`, primary), the page's tab and the sub-tab alike, so an edit is not forgotten out of sight.
- **Switching tabs keeps the edits.** The page owns the staged state and passes it down, because a tab's content is disposed when another is chosen.
- **Leaving the page asks.** Following a link or closing the window with edits staged shows "Discard unsaved changes?" with **Discard and Leave** and **Stay on This Page**; a move within the same page (a tab's `?t=`) is not leaving. Controls that would discard the edits as a side effect, such as a mode switch that reloads them, are disabled until they are saved or reset.
- **Saving reports once.** One snackbar on success, then the stored values are reloaded and become the new baseline; on failure the edits stay staged.

## Diagrams

The diagram design system covers the docs site (`docs.junctional.io`) and marketing surfaces (`junctional.io`), so diagrams read as one family across both properties. Concept diagrams are **hand-authored SVGs inlined into the page** (via `pymdownx.snippets` on the docs site): geometry lives in the SVG, and every colour lives in the site stylesheet as a `--jimdg-*` custom property, so a single SVG serves both light and dark mode through the normal theme toggle. The reference implementation is `docs/assets/diagrams/hub-and-spoke.svg` plus the "Concept diagrams" section of `docs/assets/stylesheets/custom.css`.

Diagrams use the **brand colours**, not the portal `--mud-palette-*` tokens, consistent with the brand-vs-theme rule above. The semantic roles mirror the causality-visualisation roles: purple for JIM/metaverse-side concepts, navy for Connected-System-side concepts.

### Generated diagrams

Most docs pages carry a **generated diagram**: a short `jim-diagram` spec in the page, rendered at build time by `docs/extensions/jim_diagrams.py` in the same token language as the hand-drawn concept diagrams (authoring: `docs/CLAUDE.md` > Generated diagrams). The renderer owns layout, so every page's diagram is unique in content but consistent in form. Six archetypes cover what docs pages explain:

| Archetype | Shape | Use it for |
|-----------|-------|------------|
| Flow | Input, steps in a frame, detours, output | Something that processes (a Synchronisation Rule) |
| Lifecycle | States with labelled transitions, a start dot, a dashed terminal | Something that moves between states (a Connected System and its cmdlets) |
| Anatomy | A value as a token with callouts, or an object as a card of parts; property chips | Something made of parts (an API key) |
| Decision | Questions down the left, outcomes on the right; the wanted outcome solid | A branching outcome or diagnosis (matching, troubleshooting) |
| Comparison | Options side by side against shared rows; a twelve-dot meter | "Which one do I use" (Full against Delta) |
| Map | Nodes on a grid joined along rows and columns; nodes may be links | How several things connect (the glossary) |

Each is drawn twice, wide (800 units) and narrow (360 units, for phones), and one shows per breakpoint. The visual vocabulary is shared: the hub frame for "inside this", stage boxes for steps and states, navy-outlined system boxes for what lies outside, solid purple (`--jimdg-core-*`) for the one thing to notice, lavender (`--jimdg-layer-*`) for questions and headers, purple edge labels and flows, and Plex Mono for code (`` `backticked` `` in a spec). Text renders at no less than 10px on screen at the reading width and on a phone; `scripts/Test-Diagrams.ps1` enforces that, along with labels inside their boxes, no overlaps and no line through text.

### Element tokens

| Element | Light | Dark |
|---|---|---|
| Diagram background | transparent (page shows through) | transparent |
| JIM boundary (hub container) | fill `#f8f6fd`, stroke `#5A45A2`, label `#483790` | fill `#1d1a3d`, stroke `#7B68B8`, label `#c9bfe8` |
| Metaverse core | fill `#5A45A2`, text `#ffffff`, stroke `#483790` | fill `#6a4fc2`, text `#ffffff`, stroke `#7B68B8` |
| JIM inner layer (e.g. Connectors) | fill `#ede8f8`, stroke `#7B68B8`, text `#483790` | fill `#2a2352`, stroke `#7B68B8`, text `#d5ccef` |
| Pipeline stage / neutral node | fill `#ffffff`, stroke `#b7bfca`, text `#121b29` | fill `#0d1e30`, stroke `#243a52`, text `#e0e4ea` |
| Connected System (external) | fill `#ffffff`, stroke `#1e3a5f`, text `#1A2B45` | fill `#0d1e30`, stroke `#2a4e7a`, text `#e0e4ea` |
| Planned / roadmap element | fill `#f7f7f7`, dashed stroke `#b7bfca`, text `#7a8a9a` | fill `#0a1a2c`, dashed stroke `#243a52`, text `#8a9eb4` |
| Edge (data flow) | stroke `#4a5568` | stroke `#8a9eb4` |
| Edge (JIM-internal flow) | stroke `#5A45A2`, label `#483790` | stroke `#7B68B8`, label `#c9bfe8` |
| Edge (planned flow) | dashed, `#7a8a9a` | dashed, `#5c718a` |

### Rules

- **One SVG, both themes.** No colour literals inside diagram SVGs: shapes and text carry `.jimdg-*` classes and the stylesheet's `[data-md-color-scheme]` token blocks do the theming. Adding a diagram must not add new colour values outside the token blocks.
- **Typography:** IBM Plex Sans, inherited from the page's webfonts (set via the `.jim-diagram` class). No Space Grotesk in diagrams; it is reserved for display surfaces.
- **Geometry:** 8px corner radius on nodes and containers (matching docs cards and portal panels); flat fills, no shadows or gradients. Arrowheads are explicit small polygons, not SVG markers (markers restyle unreliably across browsers).
- **Accessibility:** every diagram SVG carries `role="img"` with a `<title>` and a `<desc>` that narrates the concept.
- **Planned (roadmap) elements** are dashed, muted, and say "(planned)" in their label; no separate legend.
- **Sync-model diagrams never draw system-to-system edges**; every flow passes through JIM, visually reinforcing the hub-and-spoke metaverse pattern.
- **Ownership across the JIM boundary is shown by repeating a name, not by drawing a container.** A Connector Space belongs to a Connected System, but the space sits inside the JIM boundary and the system sits outside it, so any box enclosing both must straddle the JIM container and would imply the external system is partly inside JIM. Instead give the owned box a `.jimdg-owner-name` eyebrow carrying the owner's name verbatim (see `sync-pipeline.svg`). Use a concrete illustrative name rather than a role word: "HR System" repeated twice reads as the same system, where "Source" repeated twice still reads as generic labelling. Say so in the caption when names are illustrative.
- **Edge labels sit on their edge, and the edge is cut away behind them.** Centre the label on the line it names (`.jimdg-anchor-middle`), put the edges, arrowheads and packets inside a group carrying `mask="url(#<prefix>-labelcut)"`, and let that mask punch a small rounded rectangle out of them behind each label. The line then stops cleanly either side of the words and a packet passing underneath is occluded at the same edge. Labels live in a trailing `…-labels` group, outside the mask. `scripts/Update-DiagramLabelCuts.ps1` generates the cut rectangles from the rendered text metrics and verifies them; never hand-write one.
- **Cut, do not paint over.** The knockout stroke `.jimdg-hub-title` uses works for boundary titles because they sit on a surface whose fill colour is known, so there is an opaque colour to borrow. Edge labels mostly sit on the bare page, where there is not: the docs background is knowable but the README exports in `.github/diagrams/` render on whichever GitHub theme the reader has chosen. A mask cut is transparent, so it is correct on every background. A knockout is also wrong at label size for a second reason: it follows glyph outlines, so the edge stays visible in the space between words, and widening it to close that gap bulges the halo around the letters and slices packets into crescents. The `#ffffff` / `#000000` inside a `<mask>` are luminance, not colour, and are the one place a literal is correct: swapping them for `--jimdg-*` tokens would make the cut theme-dependent.
- **An edge too short to carry its label keeps the label beside it, at least 8 units clear.** A cut wider than the edge erases the whole edge, so the label only moves onto the line when a visible stub of at least ~28 units survives (the arrowhead alone is 10). This is the fallback for step labels and captions too, which name a stage rather than hug an edge.
- **A label crossing a node or boundary outline must be moved, never cut.** Masking a `<rect>` removes its fill along with its stroke, punching a hole in the surface. `-Check` reports these separately for that reason.
- **Mirrored geometry keeps mirrored labels.** When two edges are reflections of each other about the diagram's centre line, place their labels at reflected coordinates too (`x` and `1160-x`, same `y`); asymmetry in a symmetric composition reads as an error.
- **Boundary titles are painted last so edges pass behind them.** `.jimdg-hub-title` carries a knockout stroke in the boundary fill colour (`paint-order: stroke fill`), which only clears the edges beneath it if the title comes after them in document order (SVG paints in document order). Keep the title in a trailing `…-boundary-title` group, not inside the boundary group with its `<rect>`, and keep it the final element when adding to the file.
- **Motion: data packets, not marching dashes.** Edge animation is small dots (SMIL `animateMotion`) travelling in the direction of each arrow, in the `--jimdg-packet` token colour (`#5A45A2` light / `#9d86e8` dark); animated dashes are not used because dashes encode "planned". Packets are slow and staggered, fade in and out at the ends of their path, and appear **only on live edges** - planned edges never animate (nothing flows there yet). All packets are hidden under `prefers-reduced-motion: reduce`.
- **British English** in all labels; JIM domain entity names are Title Cased per the writing rules.

## Do's and Don'ts

### Do

- Use `--mud-palette-*` custom properties for all colour references in portal CSS.
- Use `color-mix()` for transparent variants of palette colours.
- Keep Space Grotesk to display surfaces only: hero titles, the sidebar wordmark, slide title slides.
- Self-host all fonts in the portal for air-gap compatibility.
- Maintain the H5 600 / H6 500 weight overrides when updating MudBlazor.
- Use semantic colour roles consistently: primary for metaverse-side, secondary for connected-system-side.

### Don't

- Reference `--mud-palette-*-rgb` triplets from JIM's own CSS; those exist only for MudBlazor internals.
- Promote Space Grotesk to body text, sub-headings, tables, or UI controls.
- Add drop shadows to cards or table rows.
- Use brand colours (`#5A45A2`, `#1A2B45`) in portal component code; use the `--mud-palette-*` tokens instead.
- Hard-code hex values in component CSS; always reference theme tokens.
- Load external fonts via CDN in the portal; the docs site may use CDN since it is public-web.
