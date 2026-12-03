# D365 Audit Manager & D365 Translation Manager

Two [XrmToolBox](https://www.xrmtoolbox.com) tools for Dynamics 365 / Dataverse.

| Tool | What it does |
|---|---|
| **D365 Audit Manager** | Shows organization, table and column auditing for several environments (e.g. DEV / TEST / PROD) side by side, highlights differences, lets you tick/untick or copy settings between environments, and saves in the background. |
| **D365 Translation Manager** | Shows the labels of tables, columns, choices and forms in any installed language, lets you edit them inline, explains for every cell *what* you change and *where* it is stored, and saves in the background. |

Both tools: **solution-aware** (filter by a solution, add saved changes to an unmanaged solution) · **change log** export (CSV: what changed where, old → new) ·
display names in the **base language + first additional language** by default, more languages via the **Languages** menu (remembered per tool) ·
**light and dark theme** · saving runs in the background on its own connection – keep working, open other tables meanwhile · only what changed is published.

## D365 Audit Manager

| Light | Dark |
|---|---|
| ![Audit Manager – light](docs/screenshots/audit-manager-light.png) | ![Audit Manager – dark](docs/screenshots/audit-manager-dark.png) |

1. Connect to your first environment (e.g. DEV).
2. **+ Add environment** → add TEST and PROD. Each environment becomes a column (in its XrmToolBox environment colour).
3. Enter tables, e.g. `account, contact, salesorder` (empty = all) → **Load** (F5).
4. Tick/untick → **Save** (Ctrl+S).

| Colour | Meaning |
|---|---|
| green | auditing enabled |
| white | disabled |
| yellow | changed, not saved yet |
| red | error on last save (tooltip shows the message) |
| grey “–” | table/column does not exist in this environment |
| `≠` | auditing differs between environments |

- **Right-click an environment column header**: enable/disable all visible rows there, or undo.
- **Align**: copy the settings of the selected tables (incl. all columns) from one environment to others, e.g. DEV → TEST + PROD.
- **Only differences**, **Hide locked** (audit setting locked by a managed property), search boxes.
- Select several rows + Space toggles them together in the current environment column.
- The environment bar shows **organization-wide auditing**; if it is off you can enable it there. A column is only audited when organization **and** table **and** column auditing are on – tooltips point this out.
- **Solution**: pick a solution (read from the main environment) to load only its tables/columns. With an unmanaged solution, saved changes in the main environment are added to it (table without subcomponents + changed columns) – so audit settings travel to TEST/PROD with the solution.
- **Audit data** (per environment): organization audit settings (auditing on/off, log user access, retention period), **audit log size per table** (record counts; size in GB is in the admin center → Capacity), and the **audit history of a record** (who changed which column when, old → new; exportable).
- **Change log**: everything saved in this session (environment, table, column, old → new, result, solution) as CSV.

**Saving:** environments in parallel, sequential within one environment (Dataverse locks metadata changes).
Per table/column: `RetrieveEntity`/`RetrieveAttribute` → set `IsAuditEnabled` → `UpdateEntity`/`UpdateAttribute`;
then one `PublishXml` per environment for the affected tables only.

## D365 Translation Manager

| Light | Dark |
|---|---|
| ![Translation Manager – light](docs/screenshots/translation-manager-light.png) | ![Translation Manager – dark](docs/screenshots/translation-manager-dark.png) |

1. Connect to an environment – the table list loads automatically.
2. Pick a table → tabs **Table**, **Columns**, **Choices**, **Forms**.
3. Type in a language column (double-click / F2) → yellow → **Save** (Ctrl+S).

The box **“What am I changing – and where?”** explains the selected cell: which metadata property it is,
where users see it, where it is stored – and warns about **global choices** (used in other tables too),
**form labels that override** the column display name, and items from **managed solutions** (the change becomes an active-layer customization).

| Tab | Texts | Saved with |
|---|---|---|
| Table | display name, plural name, description | `UpdateEntityRequest` |
| Columns | display name, description (toggle “Descriptions”); “Related” menu label of lookups | `UpdateAttributeRequest`, `UpdateRelationshipRequest` |
| Choices | choice / multi-select values, status reason, status, yes/no – local and global | `UpdateOptionValueRequest`, `UpdateStateValueRequest`, `UpdateAttributeRequest`, `UpdateOptionSetRequest` |
| Forms | labels of tabs, sections and fields on main, quick create, quick view and card forms | `systemform.formxml` |

**Column details:** in the Columns tab, click **▸** next to a column (or press +) to see everywhere it appears and translate it right there:
form labels (per form, header/footer), its choice values, its description, the “Related” menu label of lookup columns, and the views that show it
(info only – a view header is always the display name). The **Column details** menu expands/collapses all and chooses which of these are shown.
Every row is the same text as in the other tabs – edit it in either place.

Why it is fast: changes are batched (one request per table / column / choice value / form, `MergeLabels` so other languages stay untouched)
and published **once** at the end for the affected components – in the background, while you keep working (cells being saved are blue).

Filters: **Only missing** (pink = missing text in a selected language), search across all tabs.
Grey cells are locked (`IsRenameable = false` or a non-customizable choice).

**Solution:** pick a solution to see only its tables, columns, choices, forms and relationships. With an unmanaged solution,
saved changes are added to it (`AddSolutionComponent`: table without subcomponents + the changed column/choice/relationship/form).

**Export / Import – translate with Excel or an AI:**
1. *Export current table* or *Export all tables in the list* → **CSV** (opens in Excel) or **JSON** (for AI tools; contains short instructions).
2. Translate/correct the texts – keep the `Key` column/field unchanged.
3. *Import translations* → a preview lists every difference (table → type → where, current → new) with check boxes.
   **Stage selected** turns them yellow so you can review them table → column → form, or **Stage selected and save** does it in one go (save + publish).

**Copy to (DEV → TEST/PROD):** *+ Add environment*, then *→ TEST → Compare and copy the current table / all loaded tables*.
The tool reads the same tables in the target, shows every saved text that differs (current in TEST → new from DEV) and writes the ticked ones there
(in the background, then publishes). Texts are matched by a stable key (table, column, choice value, form/element id), which is the same in every
environment the solution was deployed to.

**Change log:** everything saved in this session (environment, table, type, where, language, old → new, result, solution) as CSV.

Not covered: view names, sitemap titles, dashboards, business process flows, web resources.

## Install

- **From the Tool Library** (after publishing): search for “D365 Audit Manager” / “D365 Translation Manager”.
- **Manually / for testing:** see [TESTING.md](TESTING.md) – `deploy.ps1` builds and copies the DLLs into XrmToolBox's `Plugins` folder.

## Build

Requirements: .NET SDK 6 or later (builds .NET Framework 4.8 via reference assemblies – no Visual Studio needed; VS 2022 opens `D365Tools.sln` as well).

```powershell
dotnet build D365Tools.sln -c Release
```

```
Directory.Build.props        repository URL, author, version – used by DLLs and NuGet packages
src/Shared/                  shared code (metadata, solutions, change log/CSV, theme, languages, dialogs), compiled into both DLLs
src/D365AuditManager/        tool 1 (MultipleConnectionsPluginControlBase) + .nuspec
src/D365TranslationManager/  tool 2 (MultipleConnectionsPluginControlBase – extra connections = “Copy to” targets) + .nuspec
.github/workflows/publish.yml  GitHub release → build, check and publish both packages to nuget.org (trusted publishing)
tools/UiPreview/             screenshots + smoke test without Dataverse (see TESTING.md)
tools/generate-icons.ps1     tool logos (PluginIcons.cs + docs/icons/*.png)
deploy.ps1                   build + copy into an XrmToolBox Plugins folder
pack.ps1                     NuGet packages for the Tool Library + checklist validation
```

Both DLLs are self-contained (no extra assemblies in the Plugins folder).

## Roadmap

The goal is generic tools that anyone can adapt to their own way of working: every tool gets the same multi-environment view (DEV / TEST / PROD side by side), and configurations can be saved and shared.

### D365 Audit Manager

- [x] **Solution-aware (ALM)** – filter by solution and add changes to an unmanaged solution instead of changing TEST/PROD directly.
- [x] **Organization settings & audit log** – user access auditing, retention period, audit log size per table, audit history of a record.
- [x] **Change log** – export of everything saved (old → new) for change management.
- [ ] **Baseline export/import** – save the audit configuration as JSON/CSV, keep it in source control, compare any environment against it and apply it.
- [ ] **Bulk rules** – e.g. “all custom columns on”, “everything except system columns”, name patterns – across tables and environments.

### D365 Translation Manager

- [x] **Export/import for translators or AI** – CSV (Excel) or JSON, then a preview to stage the changes one by one or all at once, save and publish.
- [x] **Solution-aware** – filter by solution, add changes to an unmanaged solution.
- [x] **Compare and copy between environments** – DEV → TEST/PROD with a preview of every different text.
- [x] **Change log** – export of everything saved (old → new).
- [ ] **Excel workbook (.xlsx) export/import** – one sheet per table (today: CSV that opens in Excel).
- [ ] **More components** – view names, sitemap, dashboards, business process flow stages, app names, business rule messages, web resources (RESX).
- [ ] **Search & replace + checks** – rename a term everywhere with preview, glossary, consistency and typo checks.

### New tools (all with the multi-environment view)

- [ ] **Environment Variables** – values of all environment variables in DEV/TEST/PROD side by side, highlight differences, set values.
- [ ] **Metadata Compare** – drift between environments: columns, choice values, forms, views, plugin steps.
- [ ] **Security Role Compare** – privileges of security roles and column security profiles across environments, and align them.
- [ ] **Plugin & API Overview** – plugin steps, custom APIs, webhooks and flows per environment, incl. enabled/disabled.

Ideas and votes are welcome as [GitHub issues](https://github.com/Itsum/d365-xrmtoolbox-tools/issues).

## License

[MIT](LICENSE)
