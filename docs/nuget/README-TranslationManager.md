# Itsum Translation Manager

An **[XrmToolBox](https://www.xrmtoolbox.com)** tool for Dynamics 365 / Dataverse. Install it from the XrmToolBox **Tool Library** – this package is not meant to be referenced from code.

View and edit the labels of tables, columns, choices and forms in all installed languages – and see what you change and where.

![Itsum Translation Manager](https://raw.githubusercontent.com/Itsum/xrmtoolbox-tools/main/docs/screenshots/translation-manager-light.png)

## Features

- Tabs for **Table** (display/plural name, description), **Columns** (display name, description), **Choices** (local and global, status, status reason, yes/no) and **Forms** (tabs, sections, fields)
- **Column details**: expand a column (▸) to see and translate everywhere it appears – form labels, choice values, description, the “Related” menu label of lookups, and the views that use it (info)
- **Export / Import** as CSV (Excel) or JSON (AI tools) with a preview of every change before it is staged or saved
- **Copy to** another environment: compare DEV → TEST/PROD and copy the different texts
- **Solution-aware** – filter by a solution, add saved changes to an unmanaged solution; **change log** export (CSV)
- Base language + first additional language by default, more via the **Languages** menu
- Inline editing; an explanation box tells you which metadata property a cell is, where users see it and where it is stored – with warnings for global choices, form labels that override the column name, and managed components
- Filters for missing translations (also: only tables whose name is missing), search across all tabs (Ctrl+F)
- The last tables and solutions of each environment are suggested on the next start
- **Save in the background** and keep working: changes are batched (one request per table/column/choice value/form, other languages untouched) and only the affected components are published once
- Light and dark theme

## How to use

1. Connect to an environment, enter tables (e.g. `account, contact`, empty = all) or pick a solution → **Load tables**.
2. Pick a table, type in a language column (double-click / F2).
3. **Save**.

Documentation: <https://github.com/Itsum/xrmtoolbox-tools#itsum-translation-manager> · Source and issues: <https://github.com/Itsum/xrmtoolbox-tools>

License: MIT
