# JIM.Web UI Conventions

> Blazor/MudBlazor presentation rules for `src/JIM.Web`. These are JIM-specific conventions **beyond** standard MudBlazor practice. This file loads automatically (alongside `src/CLAUDE.md`) when working anywhere under `JIM.Web`.

Universal text rules (British English, no em dashes, copyright headers) and general C# conventions live in `src/CLAUDE.md` and the root `CLAUDE.md`. This file covers only the UI layer.

## Conventions hierarchy (read first)

Prefer enforcement over documentation. When a UI convention is repeated across pages, the right home for it is a **shared component or CSS class** that makes the wrong thing inexpressible, not a paragraph here that every author must remember. A convention only lives as prose in this file when it genuinely cannot be componentised (sizing defaults, spacing, comment style). If you find yourself copy-pasting the same markup onto a third page, extract a component into `JIM.Web/Shared/` and document it in the table below instead of adding another prose rule.

## Localisation (every string, every language, same change)

**No user-visible text is written into a `.razor` or `.cs` file.** It goes in `Resources/<Area>Text.resx` (English, en-GB) and is read through the generated typed accessor (`@LayoutText.SignOut`, `Title="@CommonText.ColumnName"`), with a translation for every language in progress or released (`UiLanguages`: today French and German, `.fr.resx` and `.de.resx`) and an en-US entry where the spelling differs, **in the same change**. Write the rows in a tab-separated file and run `pwsh ./scripts/Import-PortalText.ps1 -Path <file> -Name <Area>Text`; never hand-edit the resource XML. This applies to new pages and to every edit of existing wording: changing the English means changing each translation. You write the translations yourself; nobody else will. A language still at the Planned stage is translated in its own pass when its turn comes.

- Values go in placeholders (`string.Format(CultureInfo.CurrentCulture, HomeText.NoSchedulesMatch, search)`), never concatenated; counts use `PluralRules.Choose(count, XOne, XOther)`, never an appended "s".
- Use the glossary's word for every JIM term (`engineering/localisation/glossary.json`); a new term goes in the glossary in the same change.
- New CSS uses logical properties (`margin-inline-start`, not `margin-left`), and layouts leave room for German, about 30% longer.
- `HardCodedTextConventionTests` fails the build for hard-coded text beyond its file's count in the baseline, and for any in a new file; `LocalisationResourceTests` fails a dropped placeholder, a missing en-US spelling, an off-glossary term or an incomplete released language. Something genuinely not for translation (a product or font name the scanner misreads) takes an `i18n: exempt - <why>` comment on its line or directly above.
- When you touch a file that still has hard-coded text, convert what you touch and lower the baseline (`JIM_UPDATE_LOCALISATION_BASELINE=1 dotnet test test/JIM.Web.Tests --filter HardCodedTextConventionTests`). Never raise it.

Full guide, including key naming, translating conventions and adding a language: `engineering/LOCALISATION.md`.

## Shared UI components (use these; do not hand-roll)

These components exist so a convention has a single source of truth. Prefer the component over copy-pasting markup; they live in `JIM.Web/Shared/` and are globally available (no `@using` needed).

| Component | Use for | See |
|-----------|---------|-----|
| `<SectionStack>` | The blocks of a page, tab or panel, one section gap (24px) apart; children carry no vertical margins | "Vertical spacing" below |
| `<SectionCaption>` | Helper text for the block directly above it in a `<SectionStack>`, one caption gap (8px) below it | "Vertical spacing" below |
| `<OptionStack>` | A list of tick boxes or radio buttons that each carry help: the options stack with no margin between them | "Vertical spacing" below |
| `<OptionHelp>` | The help for one option in an `<OptionStack>`, straight after its control: lines up with the label and sits close under it | "Vertical spacing" below |
| `<TableDensityToggle @bind-Dense="_dense" />` | The compact/normal row toggle in a table's `ToolBarContent` | "Row density" below |
| `<SegmentedToggle TValue="X" Options="@o" Value="@v" ValueChanged="@h" AriaLabel="..." />` | Choosing one of a few mutually exclusive settings or views (the causality panel's view, the Inspect view's Group by, the Metaverse Object's Form/Tabs/Inspect): the quiet slider, not a `MudButtonGroup`. Options are `SegmentedToggleOption<T>`; give options an `Href` to choose between sibling pages as links (`SiblingPages`), a `Tooltip` where the label alone is too terse, and an `Icon` before the label; `Dense` for rows in a list or table | `Shared/SegmentedToggle.razor` |
| `<EmptyValue />` | A table cell or inline value that is null/empty | "Empty values" below |
| `<WhitespaceValue Value="@x" />` | A value that is present but consists only of whitespace (the `<EmptyValue />` sibling) | "Empty values" below |
| `<TextValueDisplay Value="@x" />` | Any text attribute-value display: dispatches to `<EmptyValue />` / `<WhitespaceValue />` / the value | "Empty values" below |
| `<PendingValue Value="@x" Status="@s" />` | A value a Pending Export will write, shown where no confirmed value exists yet. Never colour one Info blue: it reads as a link | `Shared/PendingValue.razor` |
| `<BooleanValue Value="@x" />` | Any Boolean attribute value: the tick or cross, and the word beside it | "Boolean values" below |
| `<AlertButton Severity="@s">` | Every button inside a `MudAlert`: filled in the alert's severity colour, or `Secondary` for a lesser action beside it | "Alerts" below |
| `<PrefilledFormValidator />` | Inside any `MudForm` prefilled with an existing entity, so validity-gated buttons enable on load | "Form action gating" below |
| `<CollapsibleStackTrace StackTrace="@x" />` | Any place an error's stack trace is offered alongside its message | "Errors and stack traces" below |
| `<SearchField @bind-Value="_searchString" />` | Every box that filters a list, table or dialog as the user types | "Search and filter boxes" below |
| `<StatChip Label="Connected System Objects added" Count="@x" Color="@c" Icon="@i" />` | One count in an Activity's Outcomes: icon, colour and figure, with the exact figure always in its tooltip, so a crowded list can hide the figure | "Virtualised lists" below |
| `<RunPhaseStepper Phases="@x" />` | The steps of a Run Profile execution on an Activity | `engineering/notes/RUN_PROFILE_PHASES.md` |
| `<RunProgressMetrics ObjectsProcessed="@x" ObjectsToProcess="@y" ... />` | A running Activity's progress bar and its count, rate and time remaining | "Live progress figures" below |
| `<PageInfo Title="Connector Space" DocsPage="configuration/connected-systems.md#the-connector-space" Term="Term.ConnectorSpace">...</PageInfo>` | Saying what a page is for, and linking the docs page that covers it: the info button at the end of the page title | "Page descriptions" below |
| `<TermHint Term="Term.Projection" />` | Explaining a JIM term beside the label where an administrator first meets it | "Page descriptions" below |
| `<TooltipText Text="@x" />` | A multi-sentence tooltip explanation, inside `TooltipContent` | "Tooltips" below |
| `<NavigableMudTabs>` | Top-level page tabs (syncs the active tab to `?t=slug`) | "Tabs" below |
| `<ActivityScheduleContext ScheduleExecutionId="@x" ScheduleStepIndex="@y" />` | Saying that a Schedule produced an Activity, and linking back to its Schedule Execution | "Activity Schedule context" below |
| `<ScopedHierarchyPicker Partition="@p" OnChanged="@h" />` | Choosing which Containers in a partition JIM manages, and each one's Container Scope | "Choosing Containers" below |
| `<AttributeChip Kind="@k" Name="@n" />` | Any attribute shown as belonging to a side of the Metaverse: the `CS` / `MV` / `Ex` avatar chip | "Attribute chips" below |
| `<ObjectChip Kind="@k" TypeName="@t" Name="@n" Href="@url" />` | Any reference to a Connected System Object, Metaverse Object, Connected System, Synchronisation Rule, Pending Export, Deletion Record or Run Profile: the site's one object chip | "Object chips" below |
| `<ActivityTargetChip Activity="@a">fallback</ActivityTargetChip>` | What an Activity acted on, as the chip for that kind of object; ChildContent renders for a target with no chip kind (a setting, a certificate) | `Shared/ActivityTargetChip.razor` |
| `<InitiatorChip InitiatedByType="@t" InitiatedById="@id" InitiatedByName="@n" ... />` | Who did something (an Activity's initiator, a change's Made by, a Created by / Last updated by): the chip for what it is in JIM. `<AuditPrincipalLink />` wraps it where a person must be looked up | "Who did something" below |
| `<SystemRuleChip ConnectedSystemName="@cs" SyncRuleName="@sr" ConnectedSystemHref="@a" SyncRuleHref="@b" />` | A Connected System and the Synchronisation Rule something came through, as one pill (`[CS] system [SR] rule`), each half linking on its own. Prefer it to a CS chip and an SR chip side by side | `Shared/SystemRuleChip.razor` |
| `<SourceDot Group="@g" ShowRule="@b" />` | Naming a source quietly where many rows name sources at once: a dot in the contribution bar's colour for it and its legend label. Colours come from `ValueOriginGrouping.ColourTokenFor`, never chosen at the call site | `Shared/SourceDot.razor` |
| `<TableObjectCount Count="@x" Total="@y" ... />` | The object count in a table toolbar's title slot | "Object counts in table toolbars" below |
| `<TableEmptyState PrimaryText="..." ... />` | A table or data grid's no-rows fragment | "Table empty states" below |
| `<VirtualisedDataGrid T="X" LoadWindow="..." ... />` | Every virtualised (infinite-scroll) list | "Virtualised lists" below |
| `<VirtualisedFilterHeader TValue="X" Title="..." Name="..." Options="@o" UnfilteredValue="@any" Value="@v" ValueChanged="@h" />` | A virtualised grid's only page-owned filter when it narrows one column: a sortable header with a filter button beside it, in place of a select in the toolbar or a filter row of its own. Filters spanning several columns still go in a filter panel above the grid (`PendingExportList.razor`) | `Shared/VirtualisedFilterHeader.razor` |
| `<AttributeTable TItem="X" Items="@xs" ... />` | A table of ONE object's attributes (Connected System Object, Pending Export, Metaverse Object Table view) | "Attribute tables" below |
| `<AttributeValuesCell TValue="X" Values="@vs" TotalCount="@n">` | An attribute table's value cell: stacks up to 10 values, nests a virtualised table beyond | "Attribute tables" below |
| `<OneLineText Text="@x" Secondary="@y" />` | A cell's text (and the secondary text that would otherwise sit under it) kept to one line | "One line per row" below |
| `<OverflowList TItem="X" Items="@xs" ItemTemplate="..." Title="Roles" />` | A cell holding a list: the first item, then "+n more" | "One line per row" below |
| `<ExpressionEditor @bind-Value="_expression" Label="Expression" />` | Every field where an administrator types an expression: a syntax-highlighted, auto-growing textarea in an outlined field, with `InsertAtCursorAsync` for inserting at the caret | "Expression editing" below |
| `<SyncRuleIdentityStrip Direction="@d" MetaverseObjectTypeName="@mv" ConnectedSystemObjectTypeName="@cs" ConnectedSystemId="@id" ConnectedSystemName="@n" />` | A Synchronisation Rule's Connected System, direction and object types, beneath the page's breadcrumbs | "Synchronisation Rule identity strip" below |

## Choosing Containers

**A control for picking Containers out of a hierarchy is `<ScopedHierarchyPicker />`.** It renders one partition's Containers with the filter, the selection count, the Clear action, the tick boxes and the Container Scope control, and edits the partition's graph in place, raising `OnChanged` so the host can refresh its summary, its pending-changes state and its stale-preview notice.

Four rules are baked into it rather than left to each call site, because each has a failure mode that is invisible until a customer hits it:

- **The Container's own name leads the row; its Distinguished Name is a tooltip.** Printing the full DN on every row restates the ancestry the indentation already draws and buries the one component that tells two Containers apart. (What made this possible is a Connector fix: discovered Containers used to be *named* after their whole DN on every directory except Active Directory.)
- **Rows are ~32px and there is a filter.** A directory with a couple of hundred OUs has to be navigable, not merely renderable.
- **A hierarchy above `AutoExpandThreshold` Containers opens only as far as its selections.** Small hierarchies still open fully, which is what they have always done; expanding a large one on arrival is a wall to scroll. Expansion is seeded once, so a branch the administrator collapses stays collapsed.
- **A Container that cannot be ticked says why** ("Covered by ou=People") rather than being greyed out with no explanation.

The selection rules themselves are **not** in the component: `ContainerSelectionEditor` (JIM.Utilities) owns the cascade down a branch, the roll-up to a parent, the partition auto-selection, the filter predicate and the coverage recalculation, and is unit-tested there. They decide what a Full Import returns, so they must be testable without rendering anything. Coverage in particular is `ConnectedSystemUtilities.ApplyContainerInclusion`'s, shared with the import's own search-root resolution, so the tree can never show one scope while the import performs another.

## Attribute chips (which side of the Metaverse an attribute is on)

**An attribute rendered anywhere near an Attribute Flow is an `<AttributeChip />`.** It carries the `CS` / `MV` / `Ex` avatar that says whether the attribute belongs to a Connected System, to the Metaverse, or is a computed value.

```razor
<AttributeChip Kind="AttributeChipKind.ConnectedSystem" Name="@attribute.Name" />
<AttributeChip Kind="AttributeChipKind.Metaverse" Name="@attribute.Name" Href="@url" />
<AttributeChip Kind="AttributeChipKind.Expression" Expression="@source.Expression" />
```

The marker is not decoration. Both sides of a flow are just names, and which side is the source swaps between Inbound and Outbound, so on any surface listing flows the avatar is the only thing distinguishing "reads `department` from the directory" from "writes `department` to it". `Kind` should be derived from the data (does the source carry a Metaverse Attribute id or a Connected System one?) rather than from the flow's direction, so a malformed row cannot be labelled as the side its direction implies.

- `Tooltip` defaults to naming the side; pass a richer one where the call site knows the attribute's data type and plurality.
- `Href` makes the chip a link. Expressions never take one; they have nowhere to point.
- Expression chips render the expression itself with syntax highlighting, not the word "Expression": the expression text is the only thing telling two computed sources apart.

**Known duplicate:** `SyncRuleAttributeFlowTab.razor` still hand-rolls this markup in eleven places, in two clusters that disagree with each other (one wraps the whole chip in a rich type/plurality tooltip, the other tooltips only the avatar with generic text). Migrating it to this component is worth doing, and needs the tooltip inconsistency resolved deliberately rather than folded into an unrelated change. Do not add a twelfth copy.

## Expression editing

**Every field where an administrator types an expression is an `<ExpressionEditor />`, never a `MudTextField`.** It highlights the expression as it is typed (through `Helpers.HighlightExpression`, the same highlighter as the `Ex` chip), raises `ValueChanged` on every keystroke so gated buttons and the Expression tester follow the text, and grows from `Lines` to `MaxLines` before scrolling.

- It is a transparent textarea over an `aria-hidden` pre. The two layers take every text metric from one `site.css` rule (`.jim-expression-editor-layer`); anything that changes glyph metrics on one layer only (a bold or italic token class, a different font size) puts the colours out of step with the caret. Token classes change colour and nothing else.
- The textarea's value stays an `@bind:get`/`@bind:set` pair. A `value=` attribute plus `@oninput` loses typed characters under load, because only `@bind` tells the renderer to keep what the browser already holds; see the comment in the component.
- `Helpers.HighlightExpression` must return markup whose text content equals its input exactly, for any input, including partially typed ones. `HelpersExpressionHighlightTests` pins this with a round-trip corpus; extend it when adding a token.

## Object chips (naming any object on the site)

**A reference to a Connected System Object, a Metaverse Object, a Connected System, a Synchronisation Rule, a Pending Export, a Deletion Record or a Run Profile is an `<ObjectChip />`.** It is the site's one object chip: every such reference, inside the causality panel or anywhere else, renders through this one component, so it looks and behaves identically wherever it appears. It replaced two earlier, disagreeing components: the portal's own `ObjectChip` (CS/MV only, a MudChip/MudAvatar pair) and the causality panel's `CausalityEntityChip` (all seven kinds, its own glyph markup); this component took over `CausalityEntityChip`'s look (the glyph, type prefix and ellipsis-clipped name) and the full kind set, and `CausalityEntityChip` no longer exists.

```razor
<ObjectChip Kind="ObjectChipKind.ConnectedSystemObject" TypeName="@cso.Type.Name" Name="@ObjectDescription.ChipName(cso.Name, externalId)" Href="@url" />
<ObjectChip Kind="ObjectChipKind.MetaverseObject" TypeName="@mvo.Type.Name" Name="@displayName" Href="@url" Class="ma-0" />
<ObjectChip Kind="ObjectChipKind.SynchronisationRule" Name="@syncRule.Name" Href="@url" />
```

- **A glyph names which kind it is.** `ConnectedSystemObject` and `MetaverseObject` wear a three-letter pill (`CSO`/`MVO`), so neither is mistaken for the two-letter `Connected System` glyph (`CS`); `SynchronisationRule`/`PendingExport`/`DeletionRecord`/`RunProfile` wear two-letter circles (`SR`/`PE`/`DR`/`RP`). The three initiator kinds `<InitiatorChip />` uses, `ApiKey`/`Schedule`/`System`, wear three-letter pills (`KEY`/`SCH`/`JIM`) in their own colours (success, tertiary, and a neutral blend for System), and an `Activity` (a parent Activity) wears `ACT` with its type as the prefix and its target as the name. The glyph's own `title` spells out the full name and it is `aria-hidden`, since nothing else on the chip explains the abbreviation. `ShowGlyph="false"` drops it where something beside the chip already says what kind of object it names (a Lineage card sitting in a column whose head already carries the glyph).
- **The one naming rule: `Name` is the display name, or the external id where there is no name, never both.** Build it from `ObjectDescription.ChipName(displayName, externalId)` for a Connected System Object or Metaverse Object. The external id, where distinct from the name, belongs in the tooltip instead: `ObjectDescription.ForConnectedSystemObjectChipTooltip(typeName, displayName, externalId, connectedSystemName)` and `ForMetaverseObjectChipTooltip(typeName, displayName)` build it. When there is no display name and no external id (a provisioned object before its first export), pass no `Name`; the chip shows the type alone and the call site links the object beside it, as `ActivityRunProfileExecutionItemDetail.razor`'s Execution Summary panel does.
- **`Href` makes it a link, and only a linked chip gets the hover treatment.** `jim-chip-link` goes on the link wrapper rather than the chip because the link is the hover target; the component owns that, so no call site places the class.
- **A chip with no `Name` renders the type without a trailing colon.** The colon joins the type to the identifier, so a record with no external ID yet (nothing exported) would otherwise trail punctuation pointing at nothing.
- **A chip with no `TypeName` renders the name alone.** The inverse: where the surrounding table already carries a Type column (a Configuration Change Preview's drill-down), the chip is the side marker and the link, and repeating the type on it would spend the row's one line saying it twice.
- **`Class` is the call site's, for the surrounding geometry only:** `ma-0` inside a detail table's cell, nothing in a stack of its own. Do not restyle the chip itself per call site.
- The glyph colours (`.cso`/secondary, `.mvo`/primary, `.sys`/info, `.rule`/warning, everything else the base secondary tone) are load-bearing: the hover rule in `site.css` (`.jim-chip-link:hover .jim-object-chip`/`.jim-object-chip-glyph`) recolours by the same tokens, so a glyph class and its fill must stay in step or a badge stops responding to its own chip's hover.
- **The chip's CSS is global (`.jim-object-chip*` in `site.css`), not scoped to the causality panel.** It used to be two competing stylesheets (a `.causality-panel`-scoped `.chip`/`.glyph` set, and per-call-site `jim-mv-chip-prefix`/`jim-cs-chip-prefix` accents); both are gone. Every token is derived from the active theme's MudBlazor palette (`--mud-palette-*`, `--jim-chip-text-*`), so the chip looks identical inside and outside the panel, in every theme.

**Why this is a component.** The markup was duplicated by hand across `ActivityRunProfileExecutionItemDetail`, `PendingExportDetail` and the causality panel's own event cards, and that duplication is exactly what let defects live: the hover rule was written for the MV badge only, so every CS badge kept its resting colour when its chip filled, and the causality panel's own chip arrived at a better look than the rest of the portal and kept it to itself. See the rule's comment in `site.css` for the palette measurements behind the hover treatment.

## Who did something

**Who started an Activity, made a change, or created or last updated something is an `<InitiatorChip />`.** It renders the chip for what the initiator *is* in JIM, so the same thing reads the same wherever it appears:

| Initiator | Chip |
|-----------|------|
| A Synchronisation Rule (pass `SyncRuleName`/`SyncRuleId`) | The `<SystemRuleChip />` pill when the Connected System is known, otherwise an `SR` `<ObjectChip />` |
| A Schedule (pass `ScheduleName`) | `SCH`, linking to the Schedule Execution |
| A person | `MVO`, linking to them: a person is a Metaverse Object |
| An API key | `KEY`, linking to the key |
| JIM itself (seeding, housekeeping, a sign-in) | `JIM`, named System, never a link |
| An anonymous caller | Plain text: nothing in JIM, so no chip |

- **A rule outranks the principal.** A synchronisation's change was made by its rule, whoever started the run, so a change carrying a Synchronisation Rule shows the rule.
- **`ChangeInitiatorType` is the fallback** for a change recorded without its initiator: System still shows as System.
- `KEY`, `SCH` and `JIM` are `ObjectChip` kinds (`ApiKey`, `Schedule`, `System`) and follow every object chip rule below; they exist for this component, so reach them through it rather than placing them by hand.
- It replaced `ActivityInitiator`, an icon and a name, and the change history timeline's hand-built initiator, so an initiator no longer reads differently from the objects around it. Where a view separates who from how (the timeline's dialog: Initiated By beside Mechanism), pass only the principal and leave the rule to the how.

## Synchronisation Rule identity strip

**A Synchronisation Rule's Connected System, direction and object types are stated once, by `<SyncRuleIdentityStrip />` beneath the page's breadcrumbs.** They are facts about the rule, not settings on it, so they do not belong among the Details tab's fields (where they used to sit between Description and the first switch), and they are context for Matching, Scope and Attribute Flow as much as for Details, so they belong where every tab can see them: the slot under the breadcrumbs that the Connected System page uses for its own strip.

- **It reads left to right in the direction the data flows: the source type on the left, the destination on the right, and the arrow always pointing right.** An Inbound rule shows the Connected System type then the Metaverse type; an Outbound rule the reverse. The create form orders its two Object Type pickers the same way, and a rule that read one way while being created and another once saved would be worse than either, so change both together. The direction class (`jim-identity-flow-outbound` / `-inbound`) colours the arrow and its label. The row this replaced drew a fixed arrow, so every Inbound rule read as an export.
- The two type chips are `<ObjectChip />`s with no `Name`, which is the supported "type alone" case; do not hand-roll MV/CS avatars here.
- Nothing is shown on the New page: those facts are chosen in its form, exactly as `<AuditInfo />` is hidden until the rule exists.

## Form action gating and input immediacy

Three interaction rules that have repeatedly regressed (multiple times each on a single branch). Treat them as defaults for every form and dialog with inputs.

**1. Gate the action button on the mandatory fields; never validate-on-click only.** A primary action (Save / Add / Create / Update / Execute) MUST be `Disabled` until its mandatory inputs are present and valid. A handler that pops a `Snackbar` warning and `return`s (or worse, silently `return`s) when a required field is empty is **not** a substitute: the user can still click an obviously-incomplete form, and a silent return gives no feedback at all. Two ways, in order of preference:
- **Preferred (enforcement):** wrap the inputs in `<MudForm @bind-IsValid="_formValid">` and set `Disabled="@(!_formValid)"` on the submit button. The form derives validity from each field's `Required`/validation, so there is no separate rule to keep in sync. See `ConnectedSystemCreate.razor`, `ConnectedSystemDetailsTab.razor`.
  - **Prefilled edit forms MUST include `<PrefilledFormValidator />` inside the `MudForm`.** `MudForm.IsValid` starts `false` (its validity requires every `Required` control to have been *touched*, and its own first-render callback forces `IsValid` to `false` whenever a `Required` control exists), so a form prefilled with an existing, valid entity leaves its gated button disabled until the user pointlessly clicks in and out of a field. The shared component (`Shared/PrefilledFormValidator.razor`) receives the form via its cascading value and runs the initial validation at the right point in the form's own lifecycle, which also makes it work inside dialogs (dialog content renders through the dialog provider, so the opening component's `OnAfterRenderAsync` cannot see the form render). Do NOT hand-roll this with `@ref` + `OnAfterRenderAsync`; the parent's callback runs before `MudForm`'s and the result gets overwritten. Create forms start empty, so starting invalid is correct there; do not add this to them. See `ConnectedSystemDetailsTab.razor`, `ConnectedSystemRunProfilesTab.razor` (edit dialog).
- **When a MudForm does not fit** (inline editors, or non-field state such as "at least one day selected"): gate on a small predicate (`CanSave()` / `DisableXButton()`) that mirrors *exactly* the blocking checks in the handler, so the button and the handler cannot drift. See `ScheduleEditorDialog.CanSaveStep()`, `SyncRuleDetailScopingCriteriaGroup.DisableAddCriteriaButton()`.

**2. `Immediate="true"` on typed inputs that drive live UI.** `MudTextField` / `MudNumericField` commit their value on **blur** by default, so anything that reacts to the value (a gated button's `Disabled`, a live preview, inline `Required` validation) will not update until focus leaves the field. If the value drives live UI, set `Immediate="true"`. `MudSelect`, `MudCheckBox`, `MudRadioGroup`, `MudDatePicker` and `MudSwitch` commit on click and never need this. When the input lives inside a wrapper component (e.g. `ConnectedSystemSettingField`), the wrapper's `Immediate` parameter must be passed at **every** call site; a missed call site silently reverts that instance to blur-commit. Search and filter boxes are the one case where this rule is enforced rather than remembered; see the section below.

**3. A child value editor MUST notify its parent of edits.** A child component that mutates a by-reference model via `@bind` re-renders only itself; the parent's dependent UI (for example an Add button gated on that model) goes stale. Expose an `[Parameter] public EventCallback OnChanged`, raise it from each input via `@bind-Value:after`, and have the parent wire `OnChanged` to `StateHasChanged` (or its own handler). See `CriterionValueEditor.razor` and its hosts.

## Search and filter boxes

**A box that narrows a list as the user types is a `<SearchField />`.** Never hand-roll one from `MudTextField`: a bare `MudTextField` commits on blur, so the list sits unfiltered until focus leaves the box, and that has now regressed twice across the app while this was documented as prose alone (#864). The component bakes in `Immediate="true"`, a 300ms debounce, the magnifier adornment, the clear affordance and dense margin, so every search box behaves the same and no call site has to remember any of it.

```razor
@* Filters an in-memory list *@
<SearchField @bind-Value="_searchString" Class="mt-0" />

@* Handler reloads from the server or database: same component, longer debounce *@
<SearchField Value="@_filterInitiatedBy" ValueChanged="OnInitiatedByFilterChanged" DebounceInterval="500" />
```

- `Immediate` is deliberately **not** a parameter, and unmatched attributes are deliberately **not** splatted through, so a call site cannot reinstate blur-commit (the failure mode rule 2 above warns about for wrapper components). If a call site legitimately needs another `MudTextField` setting, add an explicit parameter to `SearchField` rather than reopening the splat.
- Raise `DebounceInterval` (to 500ms) where the change handler hits the server or database; leave it at the default where it filters an already-loaded list.
- Pass `Margin="Margin.None"` when the box sits in a form grid beside normal-density inputs; the default suits a table toolbar.

**Scope: this is about live filtering, not about the word "Search".** A field that is one criterion among several in a form the user submits with a button (Deleted Objects' query forms, the Logs filter behind **Refresh**) is not a search box; nothing filters as it is typed, so `Immediate` there changes nothing and `SearchField` would be the wrong component. Those are ordinary `MudTextField`s and carry a `@* search-convention: exempt - <why> *@` comment directly above, so the reason travels with the markup.

`SearchFieldConventionTests` (in `test/JIM.Web.Tests/`) sweeps every `.razor` file under `src/JIM.Web` and fails the build for a search-shaped `MudTextField` that is neither migrated nor exempted, so a new page cannot quietly reintroduce a blur-only box.

## Live progress figures

**A running Activity's numbers come from its counters, never from its message.** `Activity.Message` is narration: what the run is doing. The count, percentage, throughput and time remaining are derived from `ObjectsProcessed`/`ObjectsToProcess` and the `IActivityEtaTracker`, and `<RunProgressMetrics />` is the only thing that renders them.

The rule exists because the alternative shipped: the worker built progress messages that carried the count, a rate and a time remaining, the panel printed the count and percentage underneath, and the portal's own tracker printed the rate and time remaining again. Five facts appeared in nine places, and the two estimators disagreed on screen (148 obj/s beside 145 obj/s) because they sampled over different windows.

- Do not reintroduce numbers into a progress message on either side. A worker progress message that would only restate the counters should be `string.Empty`; the running step's name is the narration.
- The Activity's message belongs under the step it describes, inside `<RunProgressMetrics />`, not above the rail: context first, then the detail within it. A message that merely repeats a running step's name is suppressed there, so do not hand-roll that check at a call site.
- Two states have to say something rather than nothing, and both are easy to lose in a refactor: an unknown total (a paged import) reports what has been processed with no percentage or time remaining, and a counter that has reached its total while the step finishes reads "Finishing up". `RunProgressMetricsTests` pins both.
- PowerShell's `Get-JIMActivityProgressDisplay` is the sibling surface and follows the same rule; keep the two in step.
- **Every figure is scoped to the running step, and the readout must say so.** Each counting step resets `ObjectsToProcess`, and the ETA tracker discards its samples when that total changes, so the count, the percentage, the rate and the time remaining all describe one step. `<RunProgressMetrics />` names it ("Step 2 of 3: Processing Connected System Objects"), matching PowerShell's own phrasing. Naming rather than pointing ("the step running now") is deliberate: the stepper rail is `overflow-x: auto`, so on a long run in a narrow window the running step can be scrolled out of view while the readout is not.
- **Read a run's steps through `RunPhaseReading` (JIM.Models), never by filtering `ParentKey == null` at the call site.** Three surfaces have to agree on what "step 2 of 3" means: the progress API, the stepper and this readout. In particular a Connector's step is never the answer to "which step is running" for the figures, because the counters belong to the JIM step hosting it.

## Row density (compact-row toggle)

All data tables should let users switch between normal and compact row spacing, persisted globally so the choice follows the user across every table.

- Put `<TableDensityToggle @bind-Dense="_dense" />` as the **first** item in the table's `ToolBarContent`. If other controls sit to its left, follow it with a `<MudText Class="mx-2 mud-text-disabled">|</MudText>` separator.
- On the `MudTable` / `MudSimpleTable`: set `Dense="@_dense"`, and nothing else. The toggle only ever changes body-row spacing: `site.css` pins header cells to compact padding unconditionally (`.mud-table-root .mud-table-head .mud-table-cell`), so a header row is the same height in both states and no per-table class is involved. Do not make the `Class` attribute conditional on `_dense`; a ternary that varies the class list is a sign something is being styled that the density rule already owns. (A `dense-body-only` class was carried on fourteen tables for exactly this purpose and was never defined in any stylesheet; it was removed rather than implemented, because the global header rule already gives the intended result.)
- The page owns a `private bool _dense;` field and loads the saved preference on first render, so the table paints at the correct density immediately:
  ```csharp
  protected override async Task OnAfterRenderAsync(bool firstRender)
  {
      if (firstRender)
      {
          _dense = await PreferenceService.GetTableDenseAsync() == true;
          StateHasChanged();
      }
  }
  ```
  Inject `IUserPreferenceService PreferenceService`. No `try`/`catch` is needed here: `GetTableDenseAsync` swallows the "JS interop not ready" `InvalidOperationException` internally. Pages that gate their whole render on a `_preferencesLoaded` flag should load `_dense` alongside their other preferences inside that same gate (so there is no flash of normal-then-dense).
- `<TableDensityToggle>` owns the toolbar button and persists the toggle; do **not** add an `OnToggleDense` method or build the tooltip/icon button by hand.
- Default to normal spacing (`_dense = false`).

## Virtualised lists

**An infinite-scroll list is a `<VirtualisedDataGrid T="X">`; never hand-roll one around `MudDataGrid`'s `VirtualizeServerData`.** The component owns everything every virtualised list must get right and got wrong at least once while the pattern lived in a page: the URL round trip for search, sort and scroll position (`q`/`sort`/`desc`/`row`, written in place via `history.replaceState`, never `NavigationManager`); counting the match set once per filter change rather than once per scroll window; restoring a scroll position the virtualiser cannot reach yet; re-attaching the scroll listener when SPA navigation reuses the component; the density-dependent row height; the toolbar count; and the guarded empty-state slot. `Types/Index.razor` is the worked example.

**The grid sizes its own height; there is no height to pass.** `jimVirtualList.fit` measures where the page footer lands and gives the scroll container a height CEILING: a long list fills until the footer sits at the bottom of the viewport with the same breathing room below it as above it, on every list page, while a list of a few rows (or an empty one) collapses to its content like an ordinary table, the footer following it up the page. It re-applies on window resize and as late-loading content moves the footer, and a `site.css` fallback covers the first paint. Never reintroduce a per-page `Height="calc(100vh - Npx)"`: those constants were hand-tuned per page, went stale the moment the chrome above a grid changed, and are exactly what the measurement replaced.

A page supplies:

- **`LoadWindow`**: a `Func<VirtualisedWindowRequest, CancellationToken, Task<VirtualisedWindow<T>>>`. Two tiers, chosen by what the list can grow to:
  - **Unbounded data lists** (objects, activities, changes, pending deletions) call a repository **range read** (`offset`/`count`, not page/pageSize) that MUST honour `IncludeTotalCount` by skipping its count query and returning a null total when false; counting is the expensive half of a window read at scale. Null means "not counted", never zero. Pattern: `GetMetaverseObjectHeadersRangeAsync`.
  - **Configuration-sized lists** (Connectors, API Keys, Predefined Searches and friends) load the full list once, then filter and sort in the page and finish with `filtered.ToWindow(request)` (`VirtualisedWindowExtensions`); do not grow a database range read for a list that stays in the dozens. Pattern: `ConnectorList.razor`.
- **`Columns`**: `TemplateColumn`s, with `<VirtualisedSortHeader Title="..." />` in the `HeaderTemplate` for server-side sortable columns (the grid cascades itself as `IVirtualisedSortable`).
- **`EmptyContent`**: the context-aware empty states ("Table empty states" below); the fragment's context is the grid, so branch on `context.SearchText` and wire the action to `context.ClearSearchAsync()`.
- **`ContainerId`** (unique per grid) and, when two grids share one page, a **`UrlParameterPrefix`** each so their URL state cannot collide.
- **`StateKey`** (the route parameter) so a component instance reused across SPA navigations re-reads the URL and re-attaches its scroll tracking.

Page-owned filters (chips, presence deep links) call `RefreshAsync(invalidateTotals: true)` after changing what matches, plus `ResetScrollAsync()`; the old total describes a match set that no longer exists. Sorting deliberately does not invalidate the total. While one is applied, return the list's size before it in the window's `UnfilteredTotalItems` (`ToWindow(request, unfilteredTotal)`) so the count reads "3 of 4" as it does for a search; the grid only knows the search's baseline by itself. `ConnectedSystemList.razor` is the worked example.

**`CompactWhenCrowded="true"` makes a grid shed its chips' text when its columns would not fit, in two stages.** `jimCompactFit` sets `data-jim-compact` on the scroll container the moment the full-size table would overflow: at stage 1 `site.css` shows outcome chips (`<StatChip />`, `<RunFollowUpChips />`) by icon, and only if the table still overflows does stage 2 (`data-jim-compact="2"`) also cut initiator chips (`<InitiatorChip />`) to their tag, the detail moving to their tooltips. One busy run's outcomes are usually what overflows, and taking every initiator's name for that alone threw away detail that still fitted. It is decided by fit, not by a breakpoint, because how wide an Outcomes column needs to be depends on its rows; and each stage holds until the table is widened past where that stage was entered, so rows loading during a scroll cannot flip it back and forth. A chip that should take part needs its text in an element the CSS can hide (`jim-stat-chip-count`) and its tooltip carrying that text. The Activity list, the Operations page's Completed grid and its Schedules list use it; any chip can take part in stage 1 by carrying `jim-compact-chip`, its text in a `jim-compact-hide` span, and a tooltip with that text (the Schedules list's Trigger and Outcome chips). A page can group tables into one compact state by putting `data-jim-compact-scope` on a common ancestor: the script marks the scope too. The Operations Activity tab does, so its three tables compact together. All three are fixed-layout (`table-layout: fixed`; the Completed grid via `GridClass="jim-activity-fixed-grid"`), because in an automatic layout one wide Outcomes cell made the browser grow the whole table to honour the percentage columns, pushing it past its container whatever the chips did. A fixed-layout table clips rather than overflows, so the cells that can outgrow their column (Outcomes, Initiated By) carry `jim-compact-fit-cell`, and `jimCompactFit` reads their overflow as crowding. At stage 2 the Initiated By column (`jim-initiated-by-column` on its `<col>` or header) narrows to the tag's width in all three tables, so the room goes to Outcomes and the columns stay lined up.

**A conditional column is `Hidden`, never wrapped in an `@if`.** `MudDataGrid` orders its columns by the order they *register* with it (each `Column` adds itself on initialisation), not by their position in the markup. A column inside an `@if` whose condition is false on first render therefore registers after every column below it and appears at the far right when the condition later becomes true, however the markup reads. This is not hypothetical: the Connector Space's Secondary External Id column (derived from the first loaded window) and three of the Schema tab's attribute columns (derived from the selected Object Type, which changes under the reader) all rendered last. Write `Hidden="@(!_condition)"` on the column instead, so it registers in markup position and only its visibility changes. An `@if` remains correct where the condition is fixed for the component's lifetime (a Connector capability flag), because every column still registers on the first render.

## One line per row

**Every cell of a virtualised grid must render to exactly one line, in both densities.** The virtualiser positions rows arithmetically from a single fixed `ItemSize` (52px comfortable, 36px dense), so one taller row drifts the scroll position, the row index written to the URL and the reserved scroll space away from what is on screen, for every row below it. This is not a styling preference; it is what makes the grid able to place a row without having drawn the rows above it. Height is the other half: `site.css` fits a cell's common controls (chips, small and icon buttons, an icon on its own) into 24px at both densities, so a row is exactly 52px or 36px; a control that cannot fit 24px grows its row and brings the drift back.

A table of one object's attributes is the one exception, because it is not virtualised at all; see "Attribute tables" below.

Three shapes break it, and each has one answer:

| Shape | Answer |
|-------|--------|
| A chip (or anything) per item from a `@foreach` | `<OverflowList>`: first item inline, "+n more" opens the whole set in a dialog |
| Two stacked block elements (`MudText` renders a `<p>`) | `<OneLineText Text Secondary>`: the secondary text reads inline after the value, low-lighted |
| Unbounded free text | `<OneLineText Text>`, or the `.jim-one-line` class where the content is markup |

- **A clamp only clips inside a bounded box, so every grid with an unbounded free-text column names that column its fill column** (`HeaderClass="jim-fill-column" CellClass="jim-fill-column"`) and keeps the others to one line (`jim-nowrap` on both classes). In an auto-layout table a column is sized to its widest content, so a `.jim-one-line` cell with no bound never clips: the column grows to its longest description and the table runs past the page (Service Settings, once its descriptions moved inline). Where a second column's content is long without being the point of the row (a Service Setting's value, a password target's message), wrap that cell's content in `.jim-column-cap` instead, tightening the cap inline with `--jim-column-cap` where the default `30rem` is too generous.
- **Nothing may become unreachable.** What is clipped stays available on the element's `title`, in the `<OverflowList>` dialog, or on the detail page/panel the row already opens (the service log's Message column relies on all three: clipped, hoverable, and complete and copyable in the entry panel behind a row click).
- **`.jim-one-line` and `.jim-one-line-list` are the primitives** (`site.css`), and are used directly where a cell's content is markup rather than a string: a linkified description, an icon beside a name, a target chip followed by modifier chips. On `.jim-one-line-list`, only the child carrying `.jim-one-line-list-value` gives way; everything else on the row holds its size, so an affordance or a modifier chip can never be what a long value pushes out.
- **`<OneLineText>` uses the element's `title`, not a `MudTooltip`, and that is deliberate** rather than an oversight of the Tooltips rule below: a `MudTooltip` wraps its child in an inline-flex box of its own, which is exactly the box the ellipsis needs to be the block container, so the wrapper silently defeats the clipping it was added to explain. Do not "fix" it by migrating it.
- **Do not solve a too-tall row by raising `ItemSize`, turning virtualisation off, or dropping data.** The height is shared by every grid in the portal, and a cell's content is not the thing that should decide it.

## Attribute tables

**A table of one object's attributes is an `<AttributeTable />`, not a `VirtualisedDataGrid`, and is the one sanctioned exception to "One line per row".** An object's attributes are bounded by its schema (tens, at most a few hundred), so there is nothing to virtualise; forcing them into a virtualised grid is what once put a second telephone number behind a "+n more" dialog. The table draws every row, owns the density toggle, the count and the search box, filters and sorts the loaded rows in memory through the page's `Matches` and `Sort` functions, and keeps `q`/`sort`/`desc` in the URL (with a `UrlParameterPrefix`) exactly as the grid did. Sortable headers are `<VirtualisedSortHeader />`s inside `MudTh`, reaching the table through the same `IVirtualisedSortable` cascade.

- **The value cell is an `<AttributeValuesCell />`.** It stacks up to `InlineLimit` (10) values, matching the detail loads' per-attribute cap, and hands anything larger, or anything not loaded whole, to the page's `OverflowContent`: the nested table (`CsoMvaTable`, `MvoMvaTable`, `PendingExportMvaTable`). Never stack a capped sample, and never reintroduce a "+n more" dialog on these tables.
- **The nested table is a `VirtualisedDataGrid` with `Embedded="true"` and `MaxHeight="@NestedValueTable.MaxHeight"`.** Embedded because one sits on the page per large attribute (no URL state, no per-table density toggle); a stated height because its container is a cell, not the page.
- **A row stacking several values takes `jim-attr-row-mva`** (via `RowClassFunc`) so its cells align to the top of the stack.
- **The exception is scoped to single-object attribute tables.** A list of many objects or configuration items can grow without bound and stays a virtualised grid with one line per row and `<OverflowList>` for anything multi-valued.

## Object counts in table toolbars

A table toolbar has two anchored ends and nothing loose in between: **left** is how the table is displayed (the density toggle) followed by the page's own actions; **right** is the count followed by the search box. The count is always a `<TableObjectCount />`; the convention exists because two hand-rolled treatments had already diverged (a count baked into a title's parentheses on `PendingExportDetail`, a right-aligned "Showing x of y" on `PendingDeletionList`) before it was extracted.

The count is on the **right, immediately left of the search box**, for two reasons: "12 of 3,868" is feedback from that box, so it answers where the reader just typed; and the left slot then belongs to the primary action, which is what a page's Create button wants. It was briefly in the left slot instead, which pushed the action into the middle of the toolbar, where the loudest thing on the page was also the only one floating in open space. Where a table has a **title** and no search box (the child tables on detail pages), the count follows the title instead, since there is nothing on the right for it to answer to.

```razor
@* In a toolbar with a search box (every VirtualisedDataGrid): right side, nouns and all *@
<MudSpacer />
<TableObjectCount Count="@_totalItems" Total="@_unfilteredTotalItems"
                  SingularName="@type?.Name" PluralName="@type?.PluralName" Class="mr-3" />
<SearchField ... />

@* Beside a title: bare number, because the title already names the objects *@
<MudText Typo="Typo.h6">Attribute Changes</MudText>
<TableObjectCount Count="@_changeCount" Class="ml-2" />
```

- Pass the nouns **only when there is no title**; beside one, the bare number avoids restating it.
- Pass `Total` when the caller holds an unfiltered baseline; the text becomes "12 of 3,868 ..." while a filter narrows the list and collapses to the plain count when nothing is filtered.
- A null `Count` renders nothing (including its optional `ShowSeparator` separator, which the component owns so it cannot dangle): null is "not counted yet", and a zero in its place would read as an empty list.
- `<VirtualisedDataGrid>` builds this whole toolbar itself; a page only supplies its actions via `ToolBarExtras` (the grid adds the `|` separator after the density toggle when it has any) and never places the count or the search box by hand.

## Table empty states

A table's no-rows fragment renders a `<TableEmptyState />`, never a bare "No results" string: the message must say **why** the list is empty, because the situations mean different things and have different ways out. The Metaverse Object list (`Types/Index.razor`) is the worked example, distinguishing a search that matched nothing (with a "Clear Search" action button), a presence filter nothing satisfies, and a type with no objects at all.

- Only pass `ActionText` when the caller wires `OnAction`; a button with nothing behind it is a dead affordance.
- Inside a virtualised `MudDataGrid`, guard the fragment on a known-empty total (see the `NoRecordsContent` comment in `Types/Index.razor`): the grid renders the fragment between windows too, and an unguarded empty state flashes over data in flight.
- The block's centring and icon treatment live in `site.css` (`jim-table-empty-state`, `jim-table-empty-state-icon`); do not restyle per call site.

## Empty values

For a table cell (or inline value) that is null/empty, render `<EmptyValue />` (a low-lighted hyphen) rather than leaving the cell blank or hand-writing a dimmed span/`MudText`:

```razor
<MudTd DataLabel="Description">
    @if (string.IsNullOrEmpty(context.Description))
    {
        <EmptyValue />
    }
    else
    {
        @context.Description
    }
</MudTd>
```

- Only use it where the value can genuinely be empty (a nullable string, an optional date, etc.). Do **not** add a hyphen branch to columns that are always populated; that is dead code.
- `<EmptyValue />` renders inline. If a cell needs the placeholder centred to match the column's populated rows, wrap it: `<div class="d-flex justify-center align-center" style="height: 100%; width: 100%;"><EmptyValue /></div>`.

**Whitespace vs. empty (text attribute values).** A value can be *present but whitespace-only* (when a connected system imports whitespace and the mapping's "treat whitespace as no value" processing is off). Rendering it raw looks identical to no value, which is misleading. For any text **attribute-value** display, prefer `<TextValueDisplay Value="@x" />`: it renders `<EmptyValue />` for null/empty, `<WhitespaceValue />` (a low-lighted "(whitespace)" affordance with a tooltip visualising the characters) for whitespace-only, and the value itself otherwise. It is safe to pass a value that has already been formatted to a non-whitespace string for a non-text type (it simply renders unchanged), so string-returning value helpers can be wrapped directly: `<TextValueDisplay Value="@GetValueText(context)" />`. Use the bare `<EmptyValue />` for non-attribute fields (descriptions, names, etc.) where whitespace is not a meaningful distinction.

## Boolean values

**A Boolean attribute value is a `<BooleanValue Value="@x" />`:** the tick or cross, and "True" or "False" beside it. The label is load-bearing rather than decorative, which is why the component renders it rather than leaving it to the call site: a cross on its own reads almost identically to an attribute holding no value at all, and the Connector Space table said exactly that for as long as it rendered the icon alone.

The four surfaces showing Boolean attribute values (the Connector Space table, and the Metaverse Object detail's Form, Tabs and Table views) each carried their own copy of this markup, and the copies had already drifted: three rendered icon-plus-label at `Size.Small`, the fourth rendered a default-size icon and no label at all. The component is what stops them drifting again; `BooleanValueTests` pins the icons, the colours, the labels and the default icon size.

## Values in sentences

**A value or name placed into a sentence of portal text is inline code, composed with `InlineCode.Format(template, values...)`, and its placeholder carries no quotes.** The design rule and its scope are in `engineering/DESIGN.md` > Values and names in running text. The helper encodes each value (the message renders as markup, and values come from directories and administrators), so never build `<code class="jim-code-inline">` into a markup string by hand. Where a message mixes code values with other encoded text, use `InlineCode.Markup(value)` for each code value. `InlineCodeConventionTests` (in `test/JIM.Web.Tests/`) fails the build on a hand-written element in a C# string anywhere in `src/JIM.Web` outside `InlineCode.cs`. In Razor markup the element is fine as it is, since Razor encodes the value.

## Tooltips
- ALWAYS use `Arrow="true" Placement="Placement.Top"` on all `<MudTooltip>` components
- This ensures tooltips appear above the element with a downward-pointing arrow, consistent across the entire UI
- **Exception:** tooltips anchored to elements inside the mini-drawer (e.g. the `DrawerUserMenu` avatar when the drawer is collapsed) should use `Placement.Right` so they emerge into the main content area rather than overlapping the drawer itself. This exception is scoped to drawer-anchored tooltips only; do not extend it to other contexts.

### Tooltip text: one sentence per line

An explanatory tooltip that runs as one long line is hard to read and stretches across the page. Three rules, in the order you meet them:

1. **Write the explanation as sentences, not as one clause joined by "and".** Two facts get two sentences: "This object has been detected as deleted from the source system. It is pending removal during the next synchronisation." The same content joined with "and" is one sentence and renders as one unbroken line. This is the rule that actually decides the layout, and it lives in the string rather than in the component: `ExternalIdStatus.PendingRemoval` was the only one of three descriptions to render unbroken purely because it was written as a single clause while its two siblings were sentence pairs.
2. **Render it through `<TooltipText Text="@..." />`,** placed in `MudTooltip`'s `TooltipContent` fragment rather than its `Text` parameter. `Text` is encoded, so a `<br>` written into it renders literally. `TooltipText` splits on the sentence boundary and emits one line per sentence, passing each through Blazor's encoder rather than a `MarkupString`, so a description that ever interpolates a connected-system value cannot inject markup.
3. **Never hand-place the break.** No `<br>` and no line-break character written into a description string. Descriptions range from a few words to two sentences and get added over time, so a break authored for one string lands in the wrong place in the next and has to be re-judged every time one is added. Derive it or leave it.

A single-sentence description needs none of this and renders unchanged. The site-wide `24rem` measure cap and left-alignment (`site.css` > "Tooltip measure") is what keeps a long *single* sentence from running off the page; MudBlazor sets no `max-width` on `.mud-tooltip` at all.

## Operations demo mode

**`/admin/operations?d=true`, in Development only, fills every section of the Operations page's Activity and Schedules tabs with sample data**, so a layout can be judged fully populated without a worker: the Service Health strip, the tab badges, Queued, In Progress, Completed and the Schedules list. The page reads the flag once and cascades it as `OperationsDemoMode`; no section reads the query string itself. The data lives in `Operations*DemoData` beside the components, and actions that would read or change a real Schedule are refused with a notice.

`OperationsDemoDataTests` fails when a new outcome counter, Activity status, run type, initiator kind, Schedule status, trigger pattern, service or health status has no demo coverage, so add it to the demo data in the same change that adds it to the page.

## Configuration Change Preview panels

**Every editing surface that opens a `<ConfigurationChangePreviewPanel />` passes `OnClose`.** Point it at the surface's existing `Discard...Preview()` method (the one that forgets the Activity id, the previewed proposal and the last read), so closing removes the panel and the save confirmation stops citing the preview. The panel renders the close control only when the callback is set, so the one surface that shows a preview as a record rather than as a question, the Activity page, leaves it unset. A running preview closed this way is not cancelled; it finishes as an Activity. The affordance itself is covered by `ConfigurationChangePreviewPanelTests`; the wiring is a convention, so check it by reading the panel's call sites (`grep -n "<ConfigurationChangePreviewPanel" -A4`).

## Page descriptions

**What a page is for is said once, from a `<PageInfo />` info button at the end of the page title.** It is the last child of the title's `MudText`, it opens a popover on click, and it carries one to three plain sentences, a **Documentation** link to the docs page that covers the page (`DocsPage="..."`) and, where the page is about a glossary term (`Term="..."`), a link to that entry.

```razor
<MudText Typo="Typo.h3"><span>Connector Space:</span> <span class="mud-primary-text">@name</span>
    <PageInfo Title="Connector Space" DocsPage="configuration/connected-systems.md#the-connector-space" Term="Term.ConnectorSpace">
        The Connector Space holds this Connected System's Connected System Objects. ...
    </PageInfo>
</MudText>
```

- **Every routable page names its docs page, detail pages included.** `DocsPage` is the Markdown path under `docs/` with an optional heading anchor, never a URL: `DocsSite.PageUrl` turns it into the site's address, and naming the file is what lets COV-5 (`scripts/Test-DocsCoverage.ps1`, run on every pull request) fail the build when a page has none, or names a page or heading that does not exist. Where the page depends on what is shown, write an expression whose every choice is a string literal (`ConnectorDetail.razor` links each built-in Connector to its own page); COV-5 checks each literal and refuses an expression with none. A page with genuinely nothing to link (a landing page, a developer specimen, a feature not yet documented) goes in the `PortalPages` allow-list in `docs/.conformance/coverage.psd1` with its reason.

- **Never describe a page with a dismissible alert under the breadcrumbs.** The Connector Space list did: it cost a band of every visit's first screen until someone closed it, reappeared on the next visit because nothing remembered the dismissal, and said much the same as the info button already in the title above it. An alert is for something the reader needs to notice now; a description is for a reader who goes looking.
- `<TermHint />` is the same affordance for a **term** rather than a page: it sits beside a label (the "Project Users to the Metaverse?" switch, a tab's heading) and its wording comes from `TermDefinitions`, held verbatim in step with `docs/reference/glossary.md` by `GlossaryTermConsistencyTests`. A page title takes a `<PageInfo />`, whose words are the page's own.
- Both are `<InfoPopover />` underneath, so the popover's padding, measure, title and link treatment, and the button's alignment with the text beside it, are fixed once in `site.css` (`jim-info-popover`, `jim-info-button`). Do not restyle either at a call site, and do not hand-roll a third info button from a `MudMenu` or `MudTooltip`.
- The button's alignment inside a heading is measured against the **glyphs**, not the line box (a line box carries empty space above the capitals, so centring on it leaves the icon visibly high; see the rule's comment in `site.css`). Placed in an `align-center` flex row it needs nothing.
- **A grey `Typo.subtitle1` intro paragraph sitting under the title is the same anti-pattern as the dismissible alert above, not a milder version of it.** Both say what the page is for somewhere other than the title's own info button, and both were replaced wholesale rather than left as a second option: a page has one way of describing itself. `PageDescriptionConventionTests` (`test/JIM.Web.Tests/`) sweeps every `.razor` file under `src/JIM.Web/Pages` carrying an `@page` directive and fails the build on a `Typo.subtitle1` found between the page's `Typo.h3` title and the first `MudPaper`/`NavigableMudTabs`/`VirtualisedDataGrid`/`MudTable`/`MudGrid` that follows. A paragraph that is a deliberate exception opts out with a `@* page-description: exempt - <why> *@` comment directly above it, so the reason travels with the markup rather than living in an allowlist inside the test. Exempt today: `Pages/Index.razor` (Home) and `Pages/Admin/AdminIndex.razor` (both orient a first-time visitor to what follows, rather than describing a page with a purpose of its own), and `Pages/Admin/ThemePreview.razor` (a design specimen page for developers, not a feature page). A paragraph found deeper in a page, describing one section rather than the page as a whole (a tab's own intro, a panel's own caption), is outside the convention and is left alone; the scan stops at the first content block for exactly this reason.

## Alerts
- **A `<MudAlert>` takes MudBlazor's default variant (Text): never pass `Variant` to one.** The rule used to be the opposite, every alert `Variant.Outlined`, spelt out by hand on 158 alerts across 61 files. A default that needs no attribute cannot drift; one that must be remembered at every call site does. `AlertVariantConventionTests` sweeps every `.razor` file and fails the build for a `MudAlert` that names a `Variant`; the theme specimen page is its one exemption, because showing the variants side by side is that page's job.
- **Change alerts with a tag-aware edit, never a search-and-replace for the attribute.** `Variant="Variant.Outlined"` is also the correct, intended variant on chips, selects, text fields and destructive buttons. Removing it by hand from one page stripped it from two buttons as well, which silently turned them into text buttons.
- **Every button inside an alert is an `<AlertButton Severity="...">`, filled in the colour of the alert's severity.** Pass the alert's own severity, the same value or expression; the component picks the colour (Info, Success, Warning, Error, and the neutral default for a Normal alert), so the action reads as part of the message it answers and no call site chooses a colour. A lesser action beside the main one takes `Secondary="true"` and renders as a text button inheriting the alert's colour (`site.css` paints it, icon and all). The main action is the remedy the alert is asking for: on the export limit notice that is **Edit Run Profile**, with **View Activity** secondary. Where an alert's severity is computed, hold it in one local and pass that to the alert and its buttons, so they cannot disagree (`driftSeverity` on the Connected System page). Before this, alert buttons were filled Primary, filled in their alert's colour, filled Secondary, outlined or plain text, depending on who wrote the page.
- **`AlertButtonConventionTests` enforces it**, sweeping every `.razor` file: a `MudButton` or `MudMenu` inside a `MudAlert` fails the build, as does an `AlertButton` whose `Severity` differs from its nearest alert's, one naming its own `Variant` or `Color`, or one outside any alert. An alert that is really a decision panel, whose buttons carry consequences of their own, opts out with an `@* alert-button: exempt - <why> *@` comment directly above its `MudAlert`. The Schema Refresh Preview panel is the one today: its destructive **Apply & Remove** is red inside an amber panel, and one severity colour would hide that.
- **Alert text and links take their colour from `site.css`, never from a call site or a theme.** A Text or Outlined alert of Info, Success, Warning or Error severity is coloured on the alert itself with the `--jim-chip-text-*` label blend, so the message, its links (visited or not), inheriting buttons and the close control share one legible severity colour; the icon keeps the raw palette colour. Put a link in an alert as a plain `<MudLink>`: no class is needed. MudBlazor's own text colour, `--mud-palette-{severity}-darken`, is generated from MudBlazor's default palette rather than the theme's, which is why Info, Success and Warning alerts read faint until this rule existed. `ThemeContrastTests.EveryTheme_EveryAlertMessage_MeetsWcagAa` measures every theme; do not add a per-theme alert text colour, because theme stylesheets load after `site.css` and would silently win.

## Custom CSS in `site.css` (look at the rendered page)

Three failure modes here are invisible to `dotnet build`, invisible to bUnit (which applies no stylesheet), and invisible in a screenshot unless you take one. All three shipped at once in the Set Password dialog's progress rail, which rendered as a row of bare floating icons because none of its four classes existed.

- **A class named in markup must exist in `site.css`.** A `.razor` file referencing `jim-whatever` compiles, renders, and silently lays out as an unstyled `<div>`. After adding any `jim-`-prefixed class, grep `site.css` for it. There is no test for this: a source sweep would have to separate `Class=` from `data-testid=` and enumerate the suffixes of interpolated modifiers (`jim-x--@State(y)`), which is more parsing than the defect is worth for one incident. If it regresses again, that sweep is the escalation (pattern: `SearchFieldConventionTests`).
- **A CSS custom property is scoped to whatever selector declares it.** `--jim-phase-marker-size` was declared on `.jim-phase-stepper-h`, so the second component to use those markers resolved it to nothing and every `width`/`height`/`calc()` depending on it collapsed. Tokens shared by more than one component belong on `:root`.
- **A JIM class alone frequently loses the cascade, from two directions.** MudBlazor's stylesheet is loaded after `site.css`, so it wins every tie on specificity: `.mud-input-control` carries a blanket `margin: 0`, and a bare `.jim-my-class { margin-top: ... }` on that element is silently discarded. Separately, `site.css` and the theme files carry many `html[lang] .mud-*` rules, most of them `!important` (alert tints, `.mud-alert-position` centring, dialog paper surfaces), which beat any `.jim-my-class.mud-*` selector on specificity even when yours is `!important` too. Qualify to win: `.jim-my-class.mud-input-control` for the MudBlazor-sheet case (as `.jim-interval-number.mud-input-control` already does), `html[lang] .jim-my-class...` for the JIM-rule case. This has now cost four rounds on one branch (a checkbox offset, an alert icon's alignment, an alert's background, and the dialog surface itself); **always confirm with `getComputedStyle` that the property actually took**, because a rule that lost this way looks exactly like a rule you got slightly wrong.

**`mud-text-secondary` is not the same as `color: var(--mud-palette-text-secondary)`.** `site.css` gives that class `opacity: 0.8 !important` on top of the colour, so the two routes to "secondary text" render as two different greys while reporting an identical computed `color`. Never mix them inside one block: a paragraph carrying the class above a list inheriting the colour looks like two deliberate styles. Pick one per block; setting the colour once on the container and letting its children inherit is usually cleanest, with the one emphasised line opting back out.

**Alignment and colour are measured, not eyeballed.** For "this control should line up with that text", read both bounding boxes off the rendered page and compare centres; a nudge that looks right in one screenshot is usually a few pixels out and will be sent back. For "these two lines look different", dump `fontSize`, `fontWeight`, `color` **and `opacity`** for each: colour alone would have missed the trap above.

## Errors and stack traces
- The **error message is the thing to read**; the stack trace is for the occasions it is not enough. Never render a stack trace unconditionally beside its message: it buries the sentence that actually answers the question, and stack traces routinely run to thousands of characters.
- Use `<CollapsibleStackTrace StackTrace="@x" />` wherever a trace is available. It renders nothing when there is no trace, shows a "Show stack trace" toggle when there is, and only puts the trace in the DOM once it has been asked for. Do not hand-roll the toggle, and do not wrap it in an expansion panel of its own; that is what it already is.

## Activity Schedule context

An Activity that a Schedule produced carries `ScheduleExecutionId` and `ScheduleStepIndex`; anywhere an Activity is presented, say so and link back to the Schedule Execution that produced it. Use `<ActivityScheduleContext />` rather than hand-rolling it: the duplicated part is the load-and-derive logic (look up the execution, guard the nulls, turn the 0-based step index into the 1-based "step 3 of 6" a person reads, build the href), and the two call sites want different visual treatments.

- It renders **nothing** when `ScheduleExecutionId` is null or the execution has since been pruned, so a call site can place it unconditionally without an `@if` of its own.
- `Compact="false"` (the default) is a page-width `MudPaper Outlined` panel headed "Part of a Schedule", built to match the detail page's own panels (`Typo.h5` heading, `pa-4`); `Compact="true"` is a panel section matching the sibling `MudPaper` sections of the Operations Activity tab's Completed side panel. It is deliberately **not** an alert: the context is another section of the page, not a notice interrupting it.
- **The page-width panel is a labelled multi-line field block, not one line of chips and links.** It uses the same `MudGrid Spacing="4"` / `MudItem xs="12" sm="6" md="4"` layout, uppercase `Typo.button` + `mud-text-secondary` labels and plain values as the Summary panel it sits directly beneath on `ActivityDetail`, so the two read as siblings rather than as two unrelated designs stacked on each other. The fields are **Schedule** (the name, linked to the Schedule Execution), **Step** ("3 of 6", 1-based, omitted entirely when the Activity carries no step index rather than rendered empty) and **Schedule Execution** (the run's status chip beside the "View Schedule Execution" link).
- **The status chip must stay labelled.** The Activity page shows two chips: the Summary panel's `ActivityStatus` and this panel's `ScheduleExecutionStatus`. They describe different objects, and unlabelled a reader cannot tell which is which; the "Schedule Execution:" label is the only thing telling a reader that this one is the whole run's outcome, not this Activity's. The two enums used to disagree on the word for success ("Complete" beside "Completed"), which read as an outright contradiction; the Schedule Execution vocabulary was aligned onto `Complete` in #1196 as a deliberate breaking API change (the REST API serialises enums by name, `JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false)` in `ApiJsonConfiguration.cs`, so the member name is the wire value). `ScheduleExecutionStatusWireContractTests` pins those names now; do not rename one again without the same deliberate decision, changelog entry and documentation sweep.
- The compact treatment keeps the single-sentence form ("Part of &lt;Schedule&gt;, step 3 of 6"); it has no heading of its own and sits in a narrow side panel, so a field grid would not fit.
- `Class` is the call site's to set, because only it knows the surrounding geometry. On `ActivityDetail` it sits directly below the Summary panel, so that is `mt-6` per the Panel spacing rules; inside the Completed side panel's `gap-4` flex column it is nothing at all.
- The component guards its own lookup on the loaded execution id. Anything that polls (the Operations Activity tab's Completed section does) would otherwise query the database on every tick.
- Do **not** add it to `ActivityRunProfileExecutionItemDetail`: its subject is one object's per-item outcome, it is only ever reached from the Activity page whose panel already carries the context, and Schedule context two levels down is noise.

## Date and time display
- **Relative** ("2 hours ago"): `dateTime.ToRelativeTime()`, e.g. as the primary text under a tooltip
- **Full, human-friendly** ("12 Jul 2026 14:30:00"): `dateTime.ToFriendlyDate()` (both in `JIM.Web.Helpers`), e.g. as `MudTooltip` text revealing the precise value behind a relative-time display, or wherever a full timestamp needs to be shown. Never hand-roll a `.ToString("...")` format string for this; it duplicates a convention that already exists and drifts from it over time (this file's history: two competing inline formats had accumulated across six call sites before being consolidated back into `ToFriendlyDate()`).
- `ToFriendlyDate()` returns an unambiguous, culture-independent format (day-month-name-year, 24-hour clock with seconds); do not reintroduce culture-dependent short formats (`ToShortDateString()`/`ToShortTimeString()`) for this purpose.
- Both extension methods take a `DateTime`, not a `DateTimeOffset`; per the DateTime Handling rules in `src/CLAUDE.md`, call `.ToLocalTime()` first when the stored value is UTC and the display should be in the user's local time (the common case for tooltips over `Created`/`ChangeTime`-style fields).
- `ToShortDateString()` remains fine for a **date-only** value with no time component (e.g. `ExampleDataTemplateDetail.razor`'s Min/Max Date chips); `ToFriendlyDate()` is for full date **and** time.

## Vertical spacing

**Vertical gaps come from the design system, by role: `engineering/DESIGN.md` > Layout > Spacing.** Section gap (24px) between independent blocks, field gap (16px) within a form, caption gap (8px) from a block to its helper text. Put a page's or tab's blocks in a `<SectionStack>`, and its helper text in a `<SectionCaption>` straight after the block it describes; place no `mt-`/`mb-`/`my-`/`ma-` margins of your own, and never match a neighbouring page's value. `VerticalSpacingConventionTests` counts hand-placed vertical margins per file against a baseline that may only fall, so a new margin fails the build; migrate a page to `<SectionStack>` when you touch its layout and lower the baseline (`JIM_UPDATE_SPACING_BASELINE=1 dotnet test test/JIM.Web.Tests --filter VerticalSpacingConventionTests`). The Schema page's tabs are the worked example. Tick boxes or radio buttons that each carry help go in an `<OptionStack>`, each help an `<OptionHelp>`: never a margin between options or an `ms-12` on the help (`DESIGN.md` > Layout > Spacing > Options with help). The "Panel spacing" rules below describe pages not yet migrated (#3095); they are not a pattern for new markup.

## Panel spacing (target: uniform `mt-6` visual gaps between all block-level sections)
- Use `Class="pa-4 mt-6"` on `<MudPaper Outlined="true">` panels to ensure consistent vertical spacing between sections
- **Side by side, the same 24px.** Panels placed next to each other (a table and the detail panel it opens, two summary cards) sit 24px apart horizontally, exactly as stacked panels do vertically, so every gap between two panels on a page is the same. In a flex row that is `gap: 24px` (or `gap-6`); in a `MudGrid`, `Spacing="6"`. The Inspect view's table and attribute inspector (`.jim-inspect-layout`) are the worked example.
- Exception: the **first** panel on a page should omit `mt-6` (use just `Class="pa-4"`) so there is no unnecessary top margin
- **After breadcrumbs, no intro text**: `MudBreadcrumbs` carries its own 16px bottom padding. If the first panel directly follows it with nothing in between, a bare `Class="pa-4"` (no margin) under-shoots the uniform gap (16px only); use `Class="pa-4 mt-2"` so the combined gap lands on the ~24px target, same reasoning as the "Tabs margin" rule below
- **After intro text**: intro text is now the exception rather than the norm; see "Page descriptions" above (a page states its purpose from its title's `<PageInfo />`, not from a paragraph under it). It survives only on the handful of exempted landing/specimen pages (`Pages/Index.razor`, `Pages/Admin/AdminIndex.razor`, `Pages/Admin/ThemePreview.razor`). Where it is present, `MudText` with `Typo.subtitle1` renders as a `<p>` with its own bottom margin (~16px), and the first panel after it should use `mt-4` (not `mt-6`) so the combined gap matches `mt-6` visually
- **A `VirtualisedDataGrid` directly after breadcrumbs takes `GridClass="mt-2"`.** The grid's default top margin (`mt-5`) suits a grid that follows a block of its own page content (filter chips, a button row); straight under `MudBreadcrumbs`, whose 16px bottom padding already supplies most of the gap, the default overshoots the uniform ~24px target by half again. Same reasoning as the two rules either side of this one.
- **Tabs margin (breadcrumb-adjacent)**: `Class` on `NavigableMudTabs`/`MudTabs` **does** reach the root element (`MudTabs.TabsClassnames` includes `.AddClass(Class)`); pass it directly, never wrap in an extra `<div>`. `MudBreadcrumbs` carries its own 16px bottom padding, so when `NavigableMudTabs` directly follows a `MudBreadcrumbs` with nothing in between, use `Class="mt-2"` (not `mt-6`) so the combined gap lands on the uniform ~24px target, mirroring the "after intro text" `mt-4` rule above. Only reach for a full `mt-6` on `NavigableMudTabs` when it follows a plain block (e.g. a `MudPaper`) with no built-in padding of its own. See `ConnectedSystemDetail.razor`.
- **A notice sitting between the breadcrumbs and the tabs** (a page-level `MudAlert`, e.g. the configuration changed-since notice on `ConnectedSystemDetail.razor`) needs `Class="mt-2 mb-6"`. `mt-2` combines with the breadcrumbs' own 16px bottom padding for the 24px target above it; `mb-6` is needed below because adjacent block margins collapse to the larger of the two, and the tabs' `mt-2` alone leaves an 8px gap that reads as cramped next to every other section break on the page.
- **Tab content spacing**: Whether `TabPanelsClass` needs its own top spacing depends on the first tab's content. If the tab's content starts flush (e.g. a bare `MudPaper`/`MudText` with no top margin), use `TabPanelsClass="pt-6"` (24px, the uniform gap; `pt-5` leaves it 4px short). If the content already supplies its own top margin (e.g. a table with `Class="mt-3"`), use `TabPanelsClass="pa-0"` and let the content's own margin stand; do not stack both, it double-counts.

## Button emphasis
- **Colour says what a button does.** `Color.Primary` is the view's main action and is always `Variant.Filled`: at most one per view (a page as seen at once, or a dialog), and none on a page with no main action. Every other action is `Variant.Filled` in the default colour (pass no `Color`), or `Variant.Text` where lesser still; never `Variant.Outlined` in the default colour. `site.css` draws a filled default button from the theme's surface and lines, so it is unmistakably a button in every theme. Keep `Color.Secondary`/`Info`/`Success`/`Tertiary`/`Dark` off buttons. Full rule and worked examples: `engineering/DESIGN.md` > Buttons.
- **Destructive:** `Variant.Outlined` + `Color.Error` on a page; `Variant.Filled` + `Color.Error` only as a dialog's confirming button.
- **Row actions** repeated on every table row: `Variant.Text` + `Color.Primary`, `Size.Small`. The one exception to the colour rule: a row action reads as a link, and links are primary.
- **Dialog Cancel/Close:** a plain `MudButton` (text, default colour), never filled.
- **Choosing a view or a sibling page:** `<SegmentedToggle>`, not a `MudButtonGroup` with the chosen option filled. Options with an `Href` render as links, so sibling pages keep open-in-new-tab; the pairs live in `Shared/SiblingPages.cs`.
- Alert buttons (`<AlertButton>`) and the small filled icon buttons that act on one item in a list or table are outside the rule.
- **`ButtonEmphasisConventionTests` enforces what one file can show:** a filled button in a colour other than Primary/Error/Warning/default, an outlined button or menu in the default colour, an outlined or text button in Primary (bar a text button in a table row, `MudTd` or `td` alike), an outlined or text button in Secondary/Info/Success/Tertiary/Dark, a filled Error/Warning button outside `<DialogActions>`, more than one Primary/Error/Warning filled button that can show at once in `<DialogActions>` (if/else branches count as one; default-colour filled buttons do not count), a filled button in a table row template, and a filled `MudButtonGroup`. A deliberate exception opts out with `@* button-emphasis: exempt - <why> *@` directly above the button or the `<DialogActions>`. "One filled button per page" is for review, since a page is built from several components.

## UI element sizing
- ALWAYS use normal/default sizes for ALL UI elements when adding new components
- Text: Use `Typo.body1` (default readable size)
- Chips: Use `Size.Medium` or omit Size parameter entirely (defaults to Medium). The Size parameter still means what it says, but a Text-variant chip is a compact pill whatever its size; see "Chips" below
- Buttons: Use `Size.Medium` or omit Size parameter entirely (defaults to Medium)
- Icons: Use `Size.Medium` or omit Size parameter entirely (defaults to Medium)
- Other MudBlazor components: Omit Size parameter to use default sizing
- Only use smaller sizes (`Typo.body2`, `Size.Small`, etc.) when explicitly requested by the user
- Users prefer readable, appropriately-sized UI elements by default

## Chips

**A `Variant.Text` MudChip is the portal's standard chip, and it is styled from one place.** `site.css`
carries both halves: `--jim-chip-padding` / `--jim-chip-radius` / `--jim-chip-font-weight` give it the shape
(a compact pill with a semibold label), and the `--jim-chip-text-*` blend beside them gives the label a
colour that clears WCAG AA in every theme. A call site passes `Variant` and `Color` and nothing else.

- **Never restyle a chip at the call site**, and never hand-roll a pill from a `span` to get this look. Two
  places in the causality panel did exactly that, arriving at a better chip than the portal's and keeping it
  to themselves; promoting it here is what retired them. If a chip needs to look different, the question is
  whether the design system should change, not whether this page should opt out.
- **The shape is deliberately independent of `Size`.** `Size.Small` still yields a smaller chip, because only
  MudBlazor's per-size font size is left alone; the padding, radius and weight are the same at every size. So
  the sizing rule above is unaffected: omit `Size` and you get the standard chip.
- The one span that legitimately remains is the Table view's change chip (`.tv-kind`), whose tone arrives as
  an inline `--tone` custom property rather than a MudBlazor `Color`. It consumes the same tokens, so it
  cannot drift from the chips around it.
- **The `html[lang]` qualifier on the shape rule is load-bearing.** MudBlazor's `.mud-chip.mud-chip-size-medium`
  has the same specificity a bare `.mud-chip.mud-chip-text` would, and its stylesheet loads after `site.css`,
  so without the qualifier the height and radius silently do nothing. See "Custom CSS in `site.css`" above.

## Tabs
- Use `<NavigableMudTabs>` instead of `<MudTabs>` for all top-level page tabs; it syncs the active tab with a `?t=slug` query string, enabling browser back/forward navigation
- Use plain `<MudTabs>` only for tabs inside dialogs or nested sub-tabs where URL navigation is not needed
- **Do not pass the presentation parameters; the component's defaults are JIM's tab look.** `Elevation="0" Rounded="true" Outlined="true" ApplyEffectsToContainer="false"` are the defaults on `NavigableMudTabs` itself. MudTabs' own defaults render an unbordered, unrounded white band that reads on screen as a broken tab bar, and that is exactly what a page got by omitting them. No call site spells them out any more, so there is nothing to copy: a page that names one of the four is either opting out deliberately or restating a default. `NavigableMudTabsTests` pins the defaults and fails the build for any call site that passes `Outlined="false"` or `Rounded="false"`, so an opt-out has to be a deliberate, explained choice; `MvoDetailsTabs` is the worked example, naming only the `ApplyEffectsToContainer="true"` its tinted panel surface needs.
- **Tabs are at least 120px wide, set inside `NavigableMudTabs` with no parameter to override it.** MudTabs' own 160px minimum made a Connected System's nine tabs overflow into a scrolling strip at a 1674px window while every label needed 156px or less; `TabBarSkeleton` draws its placeholder tabs at the same 120px.
- Only `Class` and `TabPanelsClass` are routinely worth passing; see "Panel spacing" above for which values (`Class="mt-2"` after breadcrumbs, `TabPanelsClass="pt-6"` when the first tab's content starts flush)
- **A one-tab bar hides itself.** Where a page's tabs are conditional (a tab that appears only when there is something to put in it), `NavigableMudTabs` drops the bar and the panel's top padding once it sees a single panel, so the content lands where it would have with no tabs at all. Nothing to do at the call site; `HideBarWhenSingleTab="false"` opts out, for instance to stop a page's height jumping as a tab appears. Panels register during their own render, so this costs a second render pass and cannot be decided earlier.

## `@key` on loops whose contents can change

Any `@for`/`@foreach` rendering **components** whose set can change between renders MUST carry `@key` bound to something identifying the item (`@key="settingValue.Setting.Id"`), not the loop index. Without one, Blazor's diff matches children by position, so removing an item does not destroy its component: the instance is re-parameterised as its successor and keeps the internal state it built up. For a `MudTextField` inside a `MudForm` that state includes its validation result, and a stale "required" error on a field that no longer exists keeps `IsValid` false, disabling the form's submit button permanently.

That is exactly what `ConnectedSystemSettingsTab` did (found by driving the portal, not by any test): a connector whose settings are conditionally relevant via `RequiredWhenSetting`/`RequiredWhenValue` renders a different set of fields per drop-down value, so choosing any authentication method other than the default left the previous method's required-field error attached to whichever field took its place, and **Save Settings could never be enabled again**. Every field rendered correctly in isolation; the label said one setting and the error underneath named another.

- Applies to lists that are filtered, reordered, or conditionally rendered. A fixed list rendered in a fixed order does not need it, but adding it costs nothing.
- Key on a stable identity (a database id or a name), never the loop variable `i`; an index is the very thing positional matching already uses.
- Cover with a bUnit test that renders the parent, changes what the loop yields, re-renders, and asserts the vanished item's state is gone (`ConnectedSystemSettingsTabTests`). A per-component test cannot see this: the defect is in the parent's diffing, and the child is innocent.

## Razor comments
- **Section headers**: Use box-drawing delimiters: `@* ─── Section Title ─── *@` (U+2500 horizontal box-drawing character). One line, standing alone between markup blocks, to visually separate major page sections.
- **Inline comments**: Use plain comments: `@* Explanation of what follows *@`. Brief, contextual, placed immediately above or beside the relevant markup.
- Do NOT use multi-line banner comments (`===`, `amamam`, or similar filler characters). One line is enough.

## Razor directive names in markup
- **Never name a loop variable or local `attribute` in a `.razor` file.** Razor reads `@attribute` as its directive wherever it meets the token, including `@attribute.Name` inside a `@foreach (var attribute in ...)`, and fails with a misleading trio (`RZ9979` code blocks for attributes, `RZ2005` directive must start the line, `RZ1011`) pointing at the line rather than the variable. The same holds for the other directive names (`@page`, `@layout`, `@inject`, `@typeparam`, `@implements`, `@inherits`, `@using`, `@namespace`, `@preservewhitespace`, `@rendermode`). Pick `contributed`, `objectTypeAttribute`, and so on; `AuxiliaryClassesDialog.razor` is the worked example. (Rule added after that dialog cost three builds to diagnose.)

## Nullable dereference in Razor
- When accessing a nullable `.Value` property in Razor markup (e.g. `context.LastUpdated.Value`), capture it into a local variable inside the `@if (x.HasValue)` block: `var lastUpdated = context.LastUpdated.Value;` then use the local variable in markup expressions.
- This is not just a style preference: CodeQL flags the bare dereference as "Dereferenced variable may be null" (`cs/dereferenced-value-may-be-null`), and unresolved findings block the merge. Pattern-matching guards (`is > 0`, `is not null`) do not satisfy the analyser any more than `HasValue` does, and the rule applies to every nullable value type: `int?`, `bool?` and friends need the local exactly as much as `DateTime?` (two findings on PR #1013 were an `int?` beside three correctly-captured `DateTime?` fields).
- Razor files are in scope of the pre-PR CodeQL shape sweep in `src/CLAUDE.md` (`git diff origin/main... -- '*.cs' '*.razor'`); do not treat markup as exempt from the shapes listed there.
