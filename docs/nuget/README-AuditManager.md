# Itsum Audit Manager

An **[XrmToolBox](https://www.xrmtoolbox.com)** tool for Dynamics 365 / Dataverse. Install it from the XrmToolBox **Tool Library** – this package is not meant to be referenced from code.

Compare and change auditing of tables and columns across several environments (e.g. DEV / TEST / PROD) side by side.

![Itsum Audit Manager](https://raw.githubusercontent.com/Itsum/xrmtoolbox-tools/main/docs/screenshots/audit-manager-light.png)

## Features

- One column per connected environment (main connection + “Add environment”), in the XrmToolBox environment colour
- Organization, table and column auditing at a glance; `≠` marks differences, grey “–” marks items missing in an environment
- Tick/untick, right-click a column header to enable/disable all visible rows, or **Align** settings from one environment to others
- **Save in the background** – environments in parallel, keep working meanwhile; only the affected tables are published
- **Solution-aware** – filter by a solution (searchable, recently used ones in the menu), add saved changes to an unmanaged solution
- The last tables and solutions of each environment are suggested on the next start; **Ctrl+F** jumps to the search box
- **Export comparison (CSV)** – every environment side by side, for documentation or sign-off
- **Audit data** – organization settings (auditing, user access, retention), audit log size per table, audit history of a record
- **Change log** export (CSV: environment, table, column, old → new)
- Display names in the base language + first additional language, more via the **Languages** menu
- Light and dark theme

## How to use

1. Connect to your first environment, then **+ Add environment** for TEST and PROD.
2. Enter tables (e.g. `account, contact, salesorder`, empty = all) → **Load**.
3. Tick/untick → **Save**.

Documentation: <https://github.com/Itsum/xrmtoolbox-tools#itsum-audit-manager> · Source and issues: <https://github.com/Itsum/xrmtoolbox-tools>

License: MIT
