# Testing before publishing

Three layers: an automated smoke test without Dataverse, a package check, and a manual run in a real XrmToolBox.

## 1. Automated smoke test (no Dataverse needed)

```powershell
dotnet build tools\UiPreview\UiPreview.csproj -c Release
tools\UiPreview\bin\Release\net48\UiPreview.exe "$PWD\tools\UiPreview\out"
```

Writes `smoke-test.txt` (PASS/FAIL per step, exit code 1 on any FAIL) and light/dark screenshots of both tools.
It covers these Tool Library checklist items for both tools:

| Checklist item | What the smoke test does |
|---|---|
| Tool can be opened without an organization connected | creates the tool in a form without connection |
| Without a connection, controls can be used without error | clicks every toolbar button, opens every menu, toggles every option, types into filters/search, switches tabs, F5, Ctrl+S |
| Without a connection, controls that need one open the connection dialog | *Load*, *Load tables*, F5, *+ Add environment* must raise XrmToolBox's connection request |
| Tool adapts to resizing | resizes to 640×420 and 1700×1000 |
| (XrmToolBox calls the method again by name after connecting) | `UpdateConnection(..., "LoadEntities")` / `"AddEnvironment"` must find a public method |
| Light/dark theme | switches both themes at runtime |
| Stays responsive in big environments | 900 tables, 600 solutions (fake Dataverse): connecting, loading all tables, solution search, “Tables with ! only”, comparison export (36,000 rows), adding an environment whose sign-in takes 1.5 s – measures how long the UI thread is blocked (must stay well under a second) |

The test keeps the tool settings in memory – your real XrmToolBox settings are not touched.
Only the big-environment tests: `UiPreview.exe "<out>" large`.

## 2. Package check

```powershell
powershell -ExecutionPolicy Bypass -File pack.ps1 -CheckUrls
```

Packs every tool (`-Tool AuditManager` for one) and checks each `.nupkg` in `artifacts\` against the “Nuget package checklist”:
icon URL, project URL, DLL under `Plugins`, package version = DLL version, only own assemblies, `XrmToolBox` tag and dependency, authors,
description, release notes – plus the Itsum conventions (id `Itsum.<Tool>`, title “Itsum …”, `Itsum` tag, a README section for the project URL).
`-CheckUrls` also checks that the icon/project URLs are reachable (push the repository first).

## 3. Manual test in XrmToolBox

Install into a **separate sandbox** so your normal XrmToolBox stays untouched
(XrmToolBox's `/overridepath` gives the sandbox its own Plugins folder, settings and connections):

```powershell
powershell -ExecutionPolicy Bypass -File deploy.ps1 -Sandbox "C:\XtbSandbox" -XrmToolBoxExe "C:\Tools\XrmToolBox\XrmToolBox.exe"
```

Or into your normal XrmToolBox: `powershell -ExecutionPolicy Bypass -File deploy.ps1` (close XrmToolBox first).

Use a **DEV/test environment** for anything that saves.

| # | Checklist item | Steps | Expected |
|---|---|---|---|
| 1 | Dedicated large + small image | XrmToolBox → Settings → switch the tools list between large and small display | both tools show their own logo (shield / “A Ä”) |
| 2 | Opens without connection | disconnect, open both tools | no error |
| 3 | Controls need a connection → dialog | click *Load* / *Load tables* / *+ Add environment* | connection dialog; after connecting the action continues |
| 4 | Resize | resize the XrmToolBox window, drag the splitters | grids, toolbar (overflow »), panels adapt |
| 5 | With connection, no errors | Audit: connect DEV, add TEST (and PROD), load `account, contact, salesorder`, open menus, filters, right-click a column header. Translation: pick `account`, go through all tabs, change Languages, toggle Only missing/Descriptions | no error dialogs |
| 6 | Long operations are async | while loading all tables (empty filter) and while saving: scroll, switch tables, open menus | XrmToolBox stays responsive; progress in the “Loading …” cover / the coloured strip |
| 7 | Audit save | untick one column in DEV only → yellow → Save → log shows “disabled … Published” | cell turns white; reload shows the new value; maker portal → column → Advanced → auditing matches |
| 8 | Translation save | change a column display name in the second language → explanation box → Save | log shows the request + publish; the new label appears in the app in that language |
| 9 | Form label | Forms tab → change a field label → Save | only that form shows the new label |
| 10 | Global choice warning | Choices tab → a global choice value | warning in the explanation box and in the save dialog |
| 11 | Languages | Languages → tick a third language | new column appears; restart XrmToolBox → selection kept |
| 12 | Theme | Theme → Dark / Light / Windows default | whole tool switches; restart → kept |
| 13 | Close with unsaved changes | change something, close the tab | one “Discard unsaved changes?” question |
| 14 | Keep working while saving | Save, then immediately open another table / tick another column | the other table loads during the save; new changes stay yellow |
| 15 | Solution filter + add to solution | Solution → Choose a solution… → an unmanaged test solution; change a label / audit flag → Save | only the solution's tables/columns are listed; the changed column is now in the solution (maker portal) |
| 16 | Export / Import | Export current table as CSV, change a text in Excel, Import | preview shows exactly that text; “Stage selected” turns it yellow |
| 17 | Copy to | Translation Manager: Copy to → + Add environment (TEST) → Compare and copy the current table | preview lists the differences; copied texts appear in TEST after publishing |
| 18 | Audit data | Audit Manager: “Audit data ▾” on an environment chip (or toolbar Audit data → DEV) → Organization audit settings / Audit log size / Audit history of a record | values are shown (settings also before “Load”); history shows column display names; settings change only after confirming |
| 19 | Change log | after saving: Change log → CSV | one row per change with old → new and the environment URL |
| 20 | Leading/trailing spaces | a label “ Name” in Dynamics → Export → Import the unchanged file | no translation change – only an offer to remove the spaces: orange row, “[space]Name” → “Name (space removed)”, unticked |
| 23 | Big table | Translation Manager: open a big table (e.g. account), switch tabs, search, “Expand all columns” | no freezing – each step takes well under a second |
| 24 | Audit log size | Audit Manager: Audit data ▾ → Audit log size per table | logical name + display name per table (no “Microsoft.Xrm.Sdk…” text) |
| 21 | Commit by clicking elsewhere | type a translation, then click the toolbar / tab bar / an empty area (not another cell) | the cell turns yellow (staged) immediately |
| 22 | Missing base-language name | a table/column with a name only in another language | the empty language cell shows that name in grey italics (Audit grids, Translation table list) |
| 25 | Start | open a tool and connect | both tools start the same way: nothing is loaded, “Tables:” shows `account, contact, salesorder` (or your last choice in this environment, see #31), the status says to click Load; Load / Enter / F5 loads those tables (empty = all), the Solution menu loads the solution's tables |
| 26 | Solution switch | pick solution A, then B (Choose a solution…), then A again (Solution → Recently used) | only tables not read yet are requested (log: “… shown from memory”); switching back is instant; F5 reads everything again |
| 27 | Something is running | load all tables, open a big table, Audit data → Audit log size, Save | loading covers the affected area with “Loading …”; saving shows a blue strip with progress under the toolbar (you can keep working) |
| 28 | Audit history column names | a record whose history has “Attribute Audit Started/Stopped” | the Column / Logical name columns show the affected column(s) |
| 29 | Readability | look at both tools | larger font, stronger colours, a colour legend on the right of the second toolbar row; “≠” cells orange |
| 30 | XrmToolBox stays responsive | work for a while: hold the arrow key in the table list, type in both search boxes, save many changes, switch the theme, resize the window; Translation: export all tables of a solution and import the file again | XrmToolBox never shows “Not responding” (also in an environment with hundreds of solutions: connecting and switching the solution are instant); labels are read only for the table you stop on; the log keeps the last 2000 lines |
| 31 | Last choice remembered | load `account, contact`, then pick a solution; close the tool, open it again, connect to the same environment | nothing is loaded; “Tables:” shows `account, contact`; the status names the solution; Solution → *Recently used* lists it (one click loads it). Another environment has its own choice |
| 32 | Solution search | Solution → *Choose a solution…*: type part of a name or unique name, ↑/↓, Enter (or double-click); tick *Show managed solutions* | only unmanaged solutions at first (count shows how many managed are hidden); managed ones appear when ticked; the chosen one filters the tables |
| 33 | Languages menu | Languages → tick two more languages, then click outside the menu | nothing changes while ticking; the columns change once when the menu closes; Reset applies at once |
| 34 | Add environment without freezing | Audit: *+ Add environment* with a connection that is not open yet (e.g. MFA sign-in); Translation: *Copy to* → that environment | XrmToolBox stays usable while signing in (“Connecting to …” strip / cover); the environment column appears afterwards; a failed sign-in is logged in red |
| 35 | Comparison report | Audit Manager with DEV + TEST (+ PROD): Audit data → *Export comparison (CSV)…* → open in Excel | organization row, every listed table and all its columns, one column per environment (On / Off / – , “locked”, “not saved”), “Differs” = yes where they differ, notes (missing, table not audited); respects the filters |
| 36 | Tables with ! | Translation Manager: Languages with a second language → *Tables with ! only* | only tables marked “!” (name missing in a selected language) are listed; off → all again |
| 37 | Ctrl+F | both tools: click into a grid, press Ctrl+F, then Ctrl+F again | the table search gets the focus, then the column/text search (and back) |

Undo the test changes afterwards (tick back / restore the label → Save).
