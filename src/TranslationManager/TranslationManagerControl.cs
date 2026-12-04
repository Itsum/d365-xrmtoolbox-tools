using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using Itsum.Shared;
using McTools.Xrm.Connection;
using Microsoft.Xrm.Sdk;
using XrmToolBox.Extensibility;
using XrmToolBox.Extensibility.Interfaces;
using Label = System.Windows.Forms.Label;
using SolutionInfo = Itsum.Shared.SolutionInfo;

namespace Itsum.TranslationManager
{
    /// <summary>
    /// Shows the labels of an environment (tables, columns, choices, forms) in any installed language,
    /// lets you edit them inline and saves everything in the background.
    /// </summary>
    public class TranslationManagerControl : MultipleConnectionsPluginControlBase, IGitHubPlugin, IHelpPlugin
    {
        private const string LangColumnPrefix = "lang_";
        private const string ExpandColumn = "exp";
        private static readonly ItemArea[] Areas = { ItemArea.Entity, ItemArea.Fields, ItemArea.Options, ItemArea.Forms };

        private readonly Dictionary<string, EntityTranslations> _details = new Dictionary<string, EntityTranslations>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _loading = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        /// <summary>Tables whose labels could not be read – not retried automatically.</summary>
        private readonly HashSet<string> _loadFailed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<ItemArea, DataGridView> _grids = new Dictionary<ItemArea, DataGridView>();
        private readonly Timer _searchTimer = new Timer { Interval = 250 };
        private bool _searchEntities, _searchDetails;
        /// <summary>Save progress: pending count + colours at most every 200 ms (not once per request – that froze XrmToolBox).</summary>
        private readonly Timer _visualTimer = new Timer { Interval = 200 };
        private bool _visualsMain;
        /// <summary>Labels of a table are read only when it stays selected briefly – not for every table the arrow keys pass.</summary>
        private readonly Timer _detailTimer = new Timer { Interval = 250 };
        private readonly ToolSettings _settings;

        /// <summary>Every table read so far (this connection) – the list shows the chosen part of it.</summary>
        private List<EntityListItem> _entityList = new List<EntityListItem>();
        /// <summary>The whole table list was read (switching to “all” or a solution needs no request).</summary>
        private bool _allTablesLoaded;
        /// <summary>Specific tables chosen (toolbar filter); null = all, or the solution's.</summary>
        private HashSet<string> _shownNames;
        private ActivityBar _activity;
        private EntityListItem _selected;
        private DataverseEnvironment _env;
        private EnvLanguages _envLanguages;
        private List<int> _languages = new List<int>();
        private bool _busy, _saving, _filling;

        /// <summary>Expanded columns in the Columns tab ("entity.attribute") and the child rows currently shown under them.</summary>
        private readonly HashSet<string> _expanded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        /// <summary>Rows of each tab – the grids run in VirtualMode and only ask for the cells on screen.</summary>
        private readonly Dictionary<ItemArea, List<DetailRow>> _rows = new Dictionary<ItemArea, List<DetailRow>>();

        /// <summary>Sorting per tab (VirtualMode grids cannot sort themselves).</summary>
        private readonly Dictionary<ItemArea, (string column, bool ascending)> _sort = new Dictionary<ItemArea, (string column, bool ascending)>();
        private ToolStripDropDownButton _ddExpand;
        private int _operations;

        private ToolStrip _toolbar, _viewbar;
        private ToolStripTextBox _txtFilter;
        private ToolStripButton _btnLoad, _btnReloadEntity, _btnSave, _btnDiscard, _btnOnlyMissing, _btnOnlyIncomplete, _btnShowDescriptions, _btnPublish;
        private ToolStripDropDownButton _ddLanguages, _ddTheme, _ddSolution, _ddTransfer, _ddCopy;
        private ToolStripButton _btnChangeLog;

        private List<SolutionInfo> _solutions;
        private SolutionScope _scope;
        private readonly Dictionary<Guid, SolutionScope> _scopeCache = new Dictionary<Guid, SolutionScope>();
        private bool _addToSolution = true;
        private readonly ChangeLog _changeLog = new ChangeLog();
        private Label _lblEnvInfo;
        private DataGridView _gridEntities;
        private TextBox _txtEntitySearch, _txtDetailSearch;
        private Label _lblEntitiesTitle, _lblDetailTitle, _lblExplainTitle;
        private RichTextBox _txtExplain;
        private PivotBar _pivot;
        private SplitContainer _outerSplit, _innerSplit, _rightSplit;
        private StatusStrip _statusStrip;
        private ToolStripStatusLabel _lblStatus, _lblPending;
        private LogPanel _log;

        public TranslationManagerControl()
        {
            _settings = ToolSettings.Load(typeof(TranslationManagerPlugin));
            UiTheme.SetMode(_settings.Theme);
            BuildUi();
            _searchTimer.Tick += (s, e) =>
            {
                _searchTimer.Stop();
                // only the side whose search box changed
                if (_searchEntities) FillEntityGrid();
                if (_searchDetails) FillDetailGrids();
                _searchEntities = _searchDetails = false;
            };
            _visualTimer.Tick += (s, e) =>
            {
                _visualTimer.Stop();
                UpdatePendingCount();
                if (_visualsMain) RefreshDetailVisuals();
                _visualsMain = false;
            };
            _detailTimer.Tick += (s, e) =>
            {
                _detailTimer.Stop();
                if (!IsDisposed) ShowDetails();
            };
            UiTheme.Changed += OnThemeChanged;
            ApplyTheme();
        }

        public string RepositoryName => ToolInfo.GitHubRepository;
        public string UserName => ToolInfo.GitHubUser;
        public string HelpUrl => ToolInfo.HelpUrl;

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                UiTheme.Changed -= OnThemeChanged;
                _searchTimer.Dispose();
                _visualTimer.Dispose();
                _detailTimer.Dispose();
            }
            base.Dispose(disposing);
        }

        private EntityTranslations CurrentDetails =>
            _selected != null && _details.TryGetValue(_selected.LogicalName, out var d) ? d : null;

        private ItemArea ActiveArea => (ItemArea)_pivot.SelectedIndex;
        private DataGridView ActiveGrid => _grids[ActiveArea];

        #region UI

        private void BuildUi()
        {
            SuspendLayout();
            Font = UiTheme.Regular;

            // --- Toolbar ---
            _toolbar = new ToolStrip();
            _btnLoad = UiTheme.Button("Load tables", "Load the tables entered (empty = all, or the tables of the chosen solution) (F5)", (s, e) => ExecuteMethod(LoadEntities));
            _txtFilter = new ToolStripTextBox
            {
                AutoSize = false,
                Width = 220,
                Text = "account, contact, salesorder",
                ToolTipText = "Logical names, comma separated (e.g. account, contact, salesorder).\nLeave empty for all tables with a display name (or the tables of the chosen solution). Enter = Load."
            };
            _txtFilter.KeyDown += (s, e) =>
            {
                if (e.KeyCode != Keys.Enter) return;
                e.SuppressKeyPress = true;
                ExecuteMethod(LoadEntities);
            };
            _btnReloadEntity = UiTheme.Button("Reload table", "Read the labels of the selected table again from Dataverse (discards its unsaved changes)", (s, e) => ReloadCurrentEntity());
            _btnOnlyMissing = UiTheme.Toggle("Only missing", "Only show texts that are empty in one of the selected languages", false, (s, e) => FillDetailGrids());
            _btnOnlyIncomplete = UiTheme.Toggle("Tables with ! only", "Table list: only tables whose display name is missing in a selected language (marked “!”)", false, (s, e) => FillEntityGrid());
            _btnShowDescriptions = UiTheme.Toggle("Descriptions", "Also show column descriptions (tooltips) in the Columns tab", false, (s, e) => FillDetailGrids());
            _ddExpand = new ToolStripDropDownButton("Column details")
            {
                ToolTipText = "Columns tab: click ▸ next to a column to see where else it appears (forms, choices, relationship, views)\nand translate it right there. Choose here what is shown."
            };
            Menus.KeepOpenOnCheck(_ddExpand);
            BuildExpandMenu();
            _ddLanguages = new ToolStripDropDownButton("Languages") { ToolTipText = "Which languages to show and edit (saved per tool)" };
            Menus.KeepOpenOnCheck(_ddLanguages);
            _ddTheme = Menus.ThemeMenu(ChangeTheme);

            _btnSave = UiTheme.PrimaryButton("Save (0)", "Save all changes in the background (Ctrl+S)", (s, e) => SaveChanges());
            _btnDiscard = UiTheme.Button("Discard", "Undo all unsaved changes", (s, e) => DiscardChanges());
            _btnPublish = UiTheme.Toggle("Publish after save", "After saving, publish only the affected tables/choices once", true, null);
            _btnSave.Alignment = ToolStripItemAlignment.Right;
            _btnDiscard.Alignment = ToolStripItemAlignment.Right;
            _btnPublish.Alignment = ToolStripItemAlignment.Right;

            _ddSolution = new ToolStripDropDownButton("Solution: all") { ToolTipText = "Only show the tables, columns, choices, forms and relationships of one solution –\nand optionally add saved changes to it (unmanaged solutions)." };
            _ddTransfer = new ToolStripDropDownButton("Export / Import") { ToolTipText = "Export labels as CSV (Excel) or JSON (AI tools), translate them, import them again with a preview." };
            _ddTransfer.DropDownItems.Add("Export current table…", null, (s, e) => ExportLabels(false));
            _ddTransfer.DropDownItems.Add("Export all tables in the list…", null, (s, e) => ExportLabels(true));
            _ddTransfer.DropDownItems.Add(new ToolStripSeparator());
            _ddTransfer.DropDownItems.Add("Import translations (CSV / JSON)…", null, (s, e) => ImportLabels());
            _ddCopy = new ToolStripDropDownButton("Copy to") { ToolTipText = "Compare the labels with another environment (e.g. DEV → TEST/PROD) and copy the differences." };
            _btnChangeLog = UiTheme.Button("Change log (0)", "Export everything saved in this session (old → new) as CSV", (s, e) => _changeLog.Export(this, "TranslationManager"));
            _btnChangeLog.Enabled = false; // nothing to export until something was saved
            _changeLog.Changed += (s, e) =>
            {
                _btnChangeLog.Text = $"Change log ({_changeLog.Entries.Count})";
                _btnChangeLog.Enabled = true;
            };

            _toolbar.Items.AddRange(new ToolStripItem[]
            {
                _ddSolution,
                new ToolStripSeparator(),
                new ToolStripLabel("Tables:"),
                _txtFilter,
                _btnLoad,
                _btnReloadEntity,
                new ToolStripSeparator(),
                _ddTransfer,
                _ddCopy,
                _btnChangeLog,
                _btnSave,
                _btnDiscard,
                _btnPublish
            });
            UiTheme.StyleToolStrip(_toolbar);

            // second row: what is shown
            _viewbar = new ToolStrip();
            _viewbar.Items.AddRange(new ToolStripItem[]
            {
                _btnOnlyIncomplete,
                _btnOnlyMissing,
                _btnShowDescriptions,
                new ToolStripSeparator(),
                _ddExpand,
                _ddLanguages,
                _ddTheme,
                ColorLegend.Create(
                    ("Changed – not saved", () => UiTheme.PendingBack, null, "Yellow: you changed this text – it is written with “Save”."),
                    ("Saving …", () => UiTheme.SavingBack, null, "Blue: being written right now (in the background)."),
                    ("Error", () => UiTheme.ErrorBack, null, "Red: saving failed – see the log."),
                    ("Translation missing", () => UiTheme.MissingTranslationBack, null, "Pink: empty in this language while another language has a text."),
                    ("Locked", () => UiTheme.SurfaceAlt, () => UiTheme.TextDisabled, "Grey: cannot be changed (e.g. managed or not renameable)."))
            });
            UiTheme.StyleToolStrip(_viewbar);
            _viewbar.Padding = new Padding(8, 0, 8, 2);
            // toolbar buttons do not take the focus – commit a text that is still being typed first
            RebuildSolutionMenu();
            RebuildCopyMenu();

            // --- Environment info ---
            _lblEnvInfo = UiTheme.Role(new Label
            {
                Dock = DockStyle.Top,
                Height = 32,
                Padding = new Padding(10, 0, 10, 0),
                TextAlign = ContentAlignment.MiddleLeft,
                Text = "Not connected – pick an environment (DEV, TEST or PROD) in XrmToolBox.",
                AutoEllipsis = true
            }, UiRole.Alt);

            // --- Left: table list ---
            _gridEntities = new DataGridView { SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = false, ReadOnly = true };
            UiTheme.StyleGrid(_gridEntities);
            var stateCol = UiTheme.TextColumn("state", "", 26);
            stateCol.ToolTipText = "● = unsaved changes,  ! = display name missing in a selected language";
            _gridEntities.Columns.Add(stateCol);
            _gridEntities.Columns.Add(UiTheme.TextColumn("logical", "Logical name", 150));
            _gridEntities.CellFormatting += GridEntities_CellFormatting;
            _gridEntities.SelectionChanged += GridEntities_SelectionChanged;
            var entityPanel = UiHelpers.GridPanel(_gridEntities, "Tables", "Search …  Ctrl+F", out _lblEntitiesTitle, out _txtEntitySearch);
            _txtEntitySearch.TextChanged += (s, e) => { _searchEntities = true; _searchTimer.Stop(); _searchTimer.Start(); };

            // --- Right: tabs + explanation ---
            _pivot = new PivotBar();
            var gridHost = new Panel { Dock = DockStyle.Fill };
            foreach (var area in Areas)
            {
                _pivot.AddItem(AreaTitle(area));
                var grid = CreateDetailGrid(area);
                grid.Dock = DockStyle.Fill;
                grid.Visible = area == ItemArea.Entity;
                _grids[area] = grid;
                gridHost.Controls.Add(grid);
            }
            _pivot.SelectedIndexChanged += (s, e) =>
            {
                CommitPendingEdit();
                foreach (var area in Areas) _grids[area].Visible = area == ActiveArea;
                UpdateExplain();
            };

            var detailHeader = UiHelpers.Header("Select a table on the left", "Search all tabs (name, text) …  Ctrl+F", out _lblDetailTitle, out _txtDetailSearch);
            _txtDetailSearch.TextChanged += (s, e) => { _searchDetails = true; _searchTimer.Stop(); _searchTimer.Start(); };

            var explainPanel = UiTheme.Role(new Panel { Dock = DockStyle.Fill, Padding = new Padding(12, 8, 12, 6) }, UiRole.Explain);
            _lblExplainTitle = UiTheme.Role(new Label { Dock = DockStyle.Top, Height = 28, Font = UiTheme.Title, AutoEllipsis = true }, UiRole.Explain);
            _txtExplain = UiTheme.Role(new RichTextBox
            {
                Dock = DockStyle.Fill,
                ReadOnly = true,
                BorderStyle = BorderStyle.None,
                Font = UiTheme.Regular,
                ScrollBars = RichTextBoxScrollBars.Vertical,
                DetectUrls = false
            }, UiRole.Explain);
            explainPanel.Controls.Add(_txtExplain);
            explainPanel.Controls.Add(_lblExplainTitle);

            _rightSplit = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterWidth = 5, FixedPanel = FixedPanel.Panel2 };
            _rightSplit.Panel1.Controls.Add(gridHost);
            _rightSplit.Panel2.Controls.Add(explainPanel);

            var rightPanel = new Panel { Dock = DockStyle.Fill };
            rightPanel.Controls.Add(_rightSplit);
            rightPanel.Controls.Add(_pivot);
            rightPanel.Controls.Add(detailHeader);

            _innerSplit = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Vertical, SplitterWidth = 5 };
            _innerSplit.Panel1.Controls.Add(entityPanel);
            _innerSplit.Panel2.Controls.Add(rightPanel);

            // --- Log ---
            _log = new LogPanel();
            _outerSplit = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterWidth = 5, FixedPanel = FixedPanel.Panel2 };
            _outerSplit.Panel1.Controls.Add(_innerSplit);
            _outerSplit.Panel2.Controls.Add(UiHelpers.LogArea(_log));

            // --- Status bar ---
            _statusStrip = new StatusStrip { SizingGrip = false, Font = UiTheme.Regular };
            _lblStatus = new ToolStripStatusLabel("Connect to an environment to start.") { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
            _lblPending = new ToolStripStatusLabel { Font = UiTheme.Bold };
            // progress is shown in the activity strip / loading overlay – no second progress bar down here
            _statusStrip.Items.AddRange(new ToolStripItem[] { _lblStatus, _lblPending });

            // what runs in the background (saving) – under the environment line
            _activity = new ActivityBar();

            Controls.Add(_outerSplit);
            Controls.Add(_activity);
            Controls.Add(_lblEnvInfo);
            Controls.Add(_viewbar);
            Controls.Add(_toolbar);
            Controls.Add(_statusStrip);

            RebuildLanguageColumns();
            RebuildLanguageMenu();
            UpdateExplain();
            UpdateCommandState();
            ResumeLayout();
        }

        /// <summary>Tables + details (everything except the log) – covered while loading.</summary>
        private Control ContentArea => _outerSplit.Panel1;

        /// <summary>Right side (tabs + explanation) – covered while a table's labels are read.</summary>
        private Control DetailArea => _innerSplit.Panel2;

        private DataGridView CreateDetailGrid(ItemArea area)
        {
            var grid = new DataGridView
            {
                SelectionMode = DataGridViewSelectionMode.CellSelect,
                MultiSelect = false,
                EditMode = DataGridViewEditMode.EditOnKeystrokeOrF2,
                // cells are read from _rows on demand – no row objects (big tables have >10,000 form labels)
                VirtualMode = true
            };
            UiTheme.StyleGrid(grid);
            _rows[area] = new List<DetailRow>();

            string[] headers;
            int[] widths;
            switch (area)
            {
                case ItemArea.Entity:
                    headers = new[] { "Property", "Metadata", "Logical name" };
                    widths = new[] { 110, 150, 130 };
                    break;
                case ItemArea.Fields:
                    headers = new[] { "Logical name", "Type", "Property" };
                    widths = new[] { 180, 105, 95 };
                    break;
                case ItemArea.Options:
                    headers = new[] { "Column / choice", "Value", "Kind" };
                    widths = new[] { 210, 75, 95 };
                    break;
                default:
                    headers = new[] { "Form", "Element", "Name" };
                    widths = new[] { 200, 100, 150 };
                    break;
            }

            if (area == ItemArea.Fields)
            {
                var expand = UiTheme.TextColumn(ExpandColumn, "", 46);
                expand.ToolTipText = "Click ▸ to show where else this column appears (forms, choices, description, relationship, views)\nand translate it right there. “Column details” in the toolbar chooses what is shown.";
                grid.Columns.Add(expand);
            }
            grid.Columns.Add(UiTheme.TextColumn("info1", headers[0], widths[0]));
            grid.Columns.Add(UiTheme.TextColumn("info2", headers[1], widths[1]));
            grid.Columns.Add(UiTheme.TextColumn("info3", headers[2], widths[2]));

            foreach (DataGridViewColumn col in grid.Columns) col.SortMode = SortModeFor(area);
            if (area == ItemArea.Fields)
            {
                grid.CellMouseClick += (s, e) =>
                {
                    if (e.Button == MouseButtons.Left && e.RowIndex >= 0 && e.ColumnIndex >= 0 && grid.Columns[e.ColumnIndex].Name == ExpandColumn)
                        ToggleExpand(e.RowIndex);
                };
                grid.KeyDown += (s, e) =>
                {
                    var rowIndex = grid.CurrentCell?.RowIndex ?? -1;
                    if (rowIndex < 0 || grid.IsCurrentCellInEditMode) return;
                    var onExpander = grid.CurrentCell?.OwningColumn?.Name == ExpandColumn && (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter);
                    if (onExpander || e.KeyCode == Keys.Add || e.KeyCode == Keys.Subtract)
                    {
                        e.Handled = true;
                        ToggleExpand(rowIndex, e.KeyCode == Keys.Add ? true : e.KeyCode == Keys.Subtract ? false : (bool?)null);
                    }
                };
            }
            else
            {
                grid.ColumnHeaderMouseClick += (s, e) => SortBy(area, grid.Columns[e.ColumnIndex]);
            }

            grid.CellValueNeeded += (s, e) =>
            {
                var row = RowAt(area, e.RowIndex);
                if (row != null) e.Value = CellValue(row, grid.Columns[e.ColumnIndex]);
            };
            grid.CellToolTipTextNeeded += (s, e) =>
            {
                var row = RowAt(area, e.RowIndex);
                if (row == null || e.ColumnIndex < 0) return;
                var column = grid.Columns[e.ColumnIndex];
                if (column.Tag is int lcid) e.ToolTipText = CellTooltip(row.Item, lcid);
                else if (column.Name == ExpandColumn && row.Occurrences > 0)
                    e.ToolTipText = row.Expanded ? "Click to collapse (or press −)." : $"{row.Occurrences} more place(s) – click to show and translate them here (or press +).";
            };
            grid.CellValuePushed += (s, e) => DetailGrid_CellValuePushed(area, e);

            // A typed text counts as soon as you click anywhere else – not only when another cell is selected
            grid.Leave += (s, e) => CommitPendingEdit();
            grid.MouseDown += (s, e) =>
            {
                if (grid.HitTest(e.X, e.Y).Type == DataGridViewHitTestType.None) CommitPendingEdit();
            };

            grid.CellFormatting += DetailGrid_CellFormatting;
            grid.CellBeginEdit += DetailGrid_CellBeginEdit;
            grid.CurrentCellChanged += (s, e) => { if (grid.Visible && !_filling) UpdateExplain(); };
            grid.CellDoubleClick += (s, e) =>
            {
                if (e.RowIndex >= 0 && e.ColumnIndex >= 0 && grid.Columns[e.ColumnIndex].Tag is int) grid.BeginEdit(true);
            };
            return grid;
        }

        /// <summary>One column per selected language in the table list and in every tab.</summary>
        private void RebuildLanguageColumns()
        {
            foreach (var grid in _grids.Values.Concat(new[] { _gridEntities }))
            {
                if (grid.IsCurrentCellInEditMode) grid.EndEdit();
                if (grid.VirtualMode) grid.RowCount = 0; else grid.Rows.Clear();
                foreach (var col in grid.Columns.Cast<DataGridViewColumn>().Where(c => c.Name.StartsWith(LangColumnPrefix)).ToList())
                    grid.Columns.Remove(col);

                var isList = grid == _gridEntities;
                foreach (var lcid in _languages)
                {
                    var isBase = lcid == _envLanguages?.Base;
                    var col = UiTheme.TextColumn(LangColumnPrefix + lcid, Languages.Name(lcid) + (isBase && !isList ? " (base)" : ""), isList ? 110 : 170, readOnly: isList, fill: true);
                    col.Tag = lcid;
                    var area = _grids.FirstOrDefault(p => p.Value == grid);
                    if (!isList) col.SortMode = SortModeFor(area.Key);
                    col.ToolTipText = Languages.Label(lcid) + (isBase ? " – base language" : "") + (isList ? "" : "\nDouble-click or F2 to edit.");
                    grid.Columns.Add(col);
                }
            }
        }

        private void RebuildLanguageMenu()
        {
            Menus.FillLanguageMenu(_ddLanguages, _envLanguages, _languages, ChangeLanguages);
        }

        private void ChangeLanguages(List<int> selection)
        {
            var isDefault = _envLanguages != null && selection.SequenceEqual(_envLanguages.Defaults);
            _languages = selection;
            _settings.Languages = isDefault ? new int[0] : selection.ToArray();
            _settings.Save(typeof(TranslationManagerPlugin));
            RebuildLanguageColumns();
            RebuildLanguageMenu();
            ApplyTheme();
            UpdateEnvInfo();
            FillEntityGrid();
            FillDetailGrids();
        }

        private void ChangeTheme(ThemeMode mode)
        {
            _settings.Theme = mode;
            _settings.Save(typeof(TranslationManagerPlugin));
            UiTheme.SetMode(mode); // raises Changed → OnThemeChanged
        }

        private void OnThemeChanged(object sender, EventArgs e)
        {
            if (IsDisposed) return;
            if (InvokeRequired) { BeginInvoke(new Action(ApplyTheme)); return; }
            ApplyTheme();
        }

        private void ApplyTheme()
        {
            UiTheme.Apply(this);
            _lblPending.ForeColor = UiTheme.WarnText;
            _log.Recolor();
            UpdateEnvInfo();
        }

        private static string AreaTitle(ItemArea area)
        {
            switch (area)
            {
                case ItemArea.Entity: return "Table";
                case ItemArea.Fields: return "Columns";
                case ItemArea.Options: return "Choices";
                default: return "Forms";
            }
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            CommitOnClick(this);
            UiHelpers.ConfigureSplit(_outerSplit, 250, 50, _outerSplit.Height - 130);
            UiHelpers.ConfigureSplit(_innerSplit, 220, 300, Math.Max(300, (int)(_innerSplit.Width * 0.30)));
            UiHelpers.ConfigureSplit(_rightSplit, 150, 80, _rightSplit.Height - 170);
            _log.Info("How to: connect → enter tables (empty = all) or pick a Solution → Load tables → pick a table on the left → type in a language column (double-click/F2) → Save. The box below always explains WHAT and WHERE you are changing.");
            if (Service != null && _env == null) OnConnected(ConnectionDetail);
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == (Keys.Control | Keys.S)) { SaveChanges(); return true; }
            if (keyData == Keys.F5) { ExecuteMethod(LoadEntities); return true; }
            if (keyData == (Keys.Control | Keys.F)) { FocusSearch(); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        /// <summary>Ctrl+F: the search box of the area you are in (texts on the right, otherwise tables); again = the other one.</summary>
        internal void FocusSearch()
        {
            CommitPendingEdit();
            var box = _txtEntitySearch.Focused ? _txtDetailSearch
                : _txtDetailSearch.Focused ? _txtEntitySearch
                : _rightSplit.ContainsFocus ? _txtDetailSearch
                : _txtEntitySearch;
            box.Focus();
            box.SelectAll();
        }

        #endregion

        #region Connection + languages

        public override void UpdateConnection(IOrganizationService newService, ConnectionDetail detail, string actionName, object parameter)
        {
            base.UpdateConnection(newService, detail, actionName, parameter);
            // additional connections are only targets for "Copy to" – the main connection is what you edit
            if (actionName != "AdditionalOrganization") OnConnected(detail);
        }

        protected override void ConnectionDetailsUpdated(NotifyCollectionChangedEventArgs e)
        {
            RebuildCopyMenu();
        }

        /// <summary>Adds a target environment for "Copy to" (public: XrmToolBox re-invokes it by name after connecting).</summary>
        public void AddEnvironment()
        {
            AddAdditionalOrganization();
        }

        private async void OnConnected(ConnectionDetail detail)
        {
            if (AllDirty().Any()) _log.Warn("Environment changed – unsaved changes of the previous environment were discarded.");
            _env = detail != null && Service != null ? new DataverseEnvironment(detail, Service, true) : null;
            _details.Clear();
            _loading.Clear();
            _loadFailed.Clear();
            _entityList = new List<EntityListItem>();
            _allTablesLoaded = false;
            _shownNames = null;
            _selected = null;
            _envLanguages = null;
            _languages = new List<int>();
            _solutions = null;
            _scope = null;
            _scopeCache.Clear();
            RebuildSolutionMenu();
            RebuildCopyMenu();
            RebuildLanguageColumns();
            RebuildLanguageMenu();
            FillEntityGrid();
            FillDetailGrids();
            UpdatePendingCount();
            UpdateEnvInfo();
            if (_env == null) return;

            _log.Info($"Connected to {_env.Name} ({_env.Url}).");
            // suggest the tables used last time in this environment
            var remembered = _settings.ChoiceFor(_env.Url)?.Tables;
            if (remembered != null) _txtFilter.Text = remembered;
            var svc = Service;
            EnvLanguages languages;
            try
            {
                languages = await Task.Run(() => MetadataHelper.RetrieveLanguages(svc));
            }
            catch (Exception ex)
            {
                _log.Warn("Could not read the installed languages: " + MetadataHelper.ErrorText(ex));
                languages = new EnvLanguages { Base = 1033, Provisioned = new[] { 1033 } };
            }
            if (svc != Service) return;

            _envLanguages = languages;
            _env.Languages = languages;
            _languages = Languages.Order(Languages.Resolve(_settings.Languages, languages), languages);
            RebuildLanguageColumns();
            RebuildLanguageMenu();
            ApplyTheme();
            FillEntityGrid();
            FillDetailGrids();
            // nothing is loaded automatically (like the Audit Manager) – the user picks the tables in the toolbar
            SetStatus(ConnectedHint());

            try
            {
                var solutions = await Task.Run(() => Solutions.Retrieve(svc));
                if (svc != Service) return;
                _solutions = solutions;
            }
            catch (Exception ex)
            {
                if (svc != Service) return;
                _log.Warn("Could not read the solutions: " + MetadataHelper.ErrorText(ex));
                _solutions = new List<SolutionInfo>();
            }
            RebuildSolutionMenu();
            if (!_busy && _entityList.Count == 0) SetStatus(ConnectedHint());
        }

        private void UpdateEnvInfo()
        {
            if (_env == null)
            {
                _lblEnvInfo.Text = "Not connected – pick an environment (DEV, TEST or PROD) in XrmToolBox.";
                _lblEnvInfo.BackColor = UiTheme.SurfaceAlt;
                _lblEnvInfo.ForeColor = UiTheme.TextSecondary;
                return;
            }
            var langs = _envLanguages != null
                ? $"Base language: {Languages.Name(_envLanguages.Base)}  ·  Installed: {string.Join(", ", _envLanguages.All.Select(Languages.Name))}  ·  Editing: {string.Join(", ", _languages.Select(Languages.Name))}"
                : "Reading installed languages …";
            _lblEnvInfo.Text = $"Environment: {_env.Name}   ·   {_env.Url}   ·   {langs}";
            _lblEnvInfo.BackColor = _env.LooksLikeProduction ? UiTheme.WarnBack : UiTheme.SurfaceAlt;
            _lblEnvInfo.ForeColor = _env.LooksLikeProduction ? UiTheme.WarnText : UiTheme.TextSecondary;
        }

        #endregion

        #region Loading

        /// <summary>Reads the table list again – Load / F5 (public: XrmToolBox re-invokes it by name after connecting).</summary>
        public async void LoadEntities() => await LoadTablesAsync(true);

        /// <summary>
        /// Shows the chosen tables (toolbar filter, solution or all). Tables read before come from memory –
        /// only missing ones are requested, unless <paramref name="refresh"/> (Load / F5 read them again).
        /// </summary>
        private async Task LoadTablesAsync(bool refresh)
        {
            if (_saving)
            {
                SetStatus("Reloading is possible once the running save has finished – you can keep editing meanwhile.");
                return;
            }
            if (_busy || Service == null) return;
            if (_scope == null) Remember((s, url) => s.RememberTables(url, _txtFilter.Text.Trim()));
            var names = MetadataHelper.ParseNames(_txtFilter.Text);
            if (names.Count == 0 && _scope != null) names = _scope.EntityNames.ToList();
            _shownNames = _scope == null && names.Count > 0 ? new HashSet<string>(names, StringComparer.OrdinalIgnoreCase) : null;

            var all = names.Count == 0 && _scope == null; // a solution without tables reads nothing
            var known = new HashSet<string>(_entityList.Select(e => e.LogicalName), StringComparer.OrdinalIgnoreCase);
            var missing = all ? new List<string>() : refresh ? names : names.Where(n => !known.Contains(n)).ToList();
            var read = all ? refresh || !_allTablesLoaded : missing.Count > 0;
            var svc = Service;
            var watch = Stopwatch.StartNew();

            if (read)
            {
                _busy = true;
                UpdateCommandState();
                try
                {
                    List<EntityListItem> loaded;
                    using (BeginOperation(all ? "Loading the table list …" : $"Loading {missing.Count} table(s) …", ContentArea,
                               all ? "All tables with a display name – this takes a few seconds."
                                   : string.Join(", ", missing.Take(6)) + (missing.Count > 6 ? $" and {missing.Count - 6} more" : "")))
                    {
                        loaded = await Task.Run(() => TranslationService.LoadEntityList(svc, missing));
                    }
                    if (svc != Service) return;
                    var byName = (all && refresh ? new List<EntityListItem>() : _entityList)
                        .ToDictionary(e => e.LogicalName, StringComparer.OrdinalIgnoreCase);
                    foreach (var item in loaded) byName[item.LogicalName] = item;
                    _entityList = byName.Values.OrderBy(e => e.LogicalName).ToList();
                    if (all) _allTablesLoaded = true;
                    _log.Info($"{loaded.Count} table(s) read in {watch.Elapsed.TotalSeconds:0.0} s.");
                }
                catch (Exception ex)
                {
                    _log.Error("Loading tables failed: " + MetadataHelper.ErrorText(ex));
                    MessageBox.Show(this, MetadataHelper.ErrorText(ex), "Loading failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }
                finally
                {
                    _busy = false;
                    UpdateCommandState();
                }
            }

            known = new HashSet<string>(_entityList.Select(e => e.LogicalName), StringComparer.OrdinalIgnoreCase);
            var notFound = names.Where(n => !known.Contains(n)).ToList();
            if (notFound.Count > 0) _log.Warn("Not found: " + string.Join(", ", notFound));
            FillEntityGrid();
            var shown = ShownTables().Count();
            if (!read) _log.Info($"{shown} table(s) shown from memory – nothing to read (F5 reads them again).");
            SetStatus(shown > 0 ? $"{shown} table(s) – pick one on the left."
                : _scope != null && names.Count == 0 ? $"The solution “{_scope.Solution.FriendlyName}” contains no tables."
                : notFound.Count > 0 ? "Not found: " + string.Join(", ", notFound) : "No tables found.");
        }

        /// <summary>The chosen tables: of the solution, the specific names, or all read so far.</summary>
        private IEnumerable<EntityListItem> ShownTables() =>
            _entityList.Where(e => (_scope == null || _scope.ContainsEntity(e.LogicalName)) && (_shownNames == null || _shownNames.Contains(e.LogicalName)));

        private async Task LoadDetailsAsync(string entity)
        {
            if (_loading.Contains(entity) || Service == null || IsDisposed) return;
            _loading.Add(entity);
            UpdateDetailTitle();
            var svc = Service;
            var preferred = _languages.Count > 0 ? _languages[0] : _envLanguages?.Base ?? 1033;
            try
            {
                using (BeginOperation($"Loading the labels of {entity} …", DetailArea,
                           "Columns, choices, forms and views in all languages. You can pick another table on the left meanwhile."))
                {
                    var sw = Stopwatch.StartNew();
                    var details = await Task.Run(() => TranslationService.LoadEntity(svc, entity, preferred));
                    if (svc != Service || IsDisposed) return;
                    _details[entity] = details;
                    _loadFailed.Remove(entity);
                    _log.Info($"{entity}: {details.FieldItems.Count(i => i.Kind == ItemKind.AttributeDisplayName)} columns, {details.OptionItems.Count} choice values, " +
                              $"{details.FormItems.Select(f => f.FormId).Distinct().Count()} forms with {details.FormItems.Count} labels ({sw.Elapsed.TotalSeconds:0.0} s).");
                }
            }
            catch (Exception ex)
            {
                // no automatic retry (that would hammer Dataverse) – clicking the table again or “Reload table” retries
                _loadFailed.Add(entity);
                if (!IsDisposed) _log.Error($"{entity}: loading failed – {MetadataHelper.ErrorText(ex)}  (click the table again or “Reload table” to retry)");
            }
            finally
            {
                _loading.Remove(entity);
            }
            if (IsDisposed) return;
            if (_selected?.LogicalName == entity) ShowDetails();
            RefreshEntityListRow(entity);
        }

        private void ReloadCurrentEntity()
        {
            if (_selected == null) return;
            if (_saving)
            {
                SetStatus("Reloading is possible once the running save has finished.");
                return;
            }
            var details = CurrentDetails;
            if (details != null && details.All.Any(i => i.Dirty) &&
                MessageBox.Show(this, $"Discard unsaved changes in {_selected.LogicalName} and reload?", "Reload",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            _details.Remove(_selected.LogicalName);
            _loadFailed.Remove(_selected.LogicalName);
            UpdatePendingCount();
            ShowDetails();
        }

        #endregion

        #region Table list

        private void FillEntityGrid()
        {
            _filling = true;
            try
            {
                var search = _txtEntitySearch.Text.Trim();
                var chosen = ShownTables().ToList();
                var rows = chosen.Where(e => e.Matches(search) && (!_btnOnlyIncomplete.Checked || NameMissing(e)))
                    .Select(CreateEntityRow).ToArray();
                UiHelpers.Refill(_gridEntities, rows);
                _lblEntitiesTitle.Text = chosen.Count == 0 ? "Tables" : $"Tables ({rows.Length} of {chosen.Count})";
            }
            finally
            {
                _filling = false;
            }
            var current = _gridEntities.CurrentRow?.Tag as EntityListItem;
            if (current != _selected)
            {
                _selected = current;
                ShowDetails();
            }
            UpdateCommandState();
        }

        private DataGridViewRow CreateEntityRow(EntityListItem item)
        {
            var row = new DataGridViewRow { Tag = item };
            var values = new List<object> { EntityState(item, out var tooltip), item.LogicalName };
            values.AddRange(_languages.Select(l => (object)item.Label(l)));
            row.CreateCells(_gridEntities, values.ToArray());
            row.Cells[0].ToolTipText = tooltip;
            return row;
        }

        private string EntityState(EntityListItem item, out string tooltip)
        {
            var pending = _details.TryGetValue(item.LogicalName, out var d) ? d.All.Count(i => i.Dirty) : 0;
            if (pending > 0)
            {
                tooltip = $"{pending} unsaved change(s)";
                return "●";
            }
            var missing = _languages.Where(l => string.IsNullOrWhiteSpace(item.Label(l))).ToList();
            if (missing.Count > 0)
            {
                tooltip = "Display name missing in: " + string.Join(", ", missing.Select(Languages.Name));
                return "!";
            }
            tooltip = null;
            return string.Empty;
        }

        /// <summary>The table's display name is empty in a selected language (“!” in the list).</summary>
        private bool NameMissing(EntityListItem item) => _languages.Any(l => string.IsNullOrWhiteSpace(item.Label(l)));

        private void RefreshEntityListRow(string entity)
        {
            var row = _gridEntities.Rows.Cast<DataGridViewRow>().FirstOrDefault(r => (r.Tag as EntityListItem)?.LogicalName == entity);
            if (row != null) RefreshEntityListRow(row);
        }

        private void RefreshEntityListRow(DataGridViewRow row)
        {
            var item = (EntityListItem)row.Tag;
            row.Cells["state"].Value = EntityState(item, out var tooltip);
            row.Cells["state"].ToolTipText = tooltip;
            foreach (var lcid in _languages) row.Cells[LangColumnPrefix + lcid].Value = item.Label(lcid);
        }

        private void GridEntities_CellFormatting(object sender, DataGridViewCellFormattingEventArgs e)
        {
            if (e.RowIndex < 0) return;
            var col = _gridEntities.Columns[e.ColumnIndex].Name;
            if (col == "state")
            {
                e.CellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
                e.CellStyle.Font = UiTheme.Bold;
                e.CellStyle.ForeColor = Equals(e.Value, "●") ? UiTheme.Accent : UiTheme.WarnText;
            }
            else if (col == "logical")
            {
                e.CellStyle.Font = UiTheme.Mono;
            }
            else if (col.StartsWith(LangColumnPrefix, StringComparison.Ordinal) && string.IsNullOrEmpty(e.Value as string)
                     && _gridEntities.Rows[e.RowIndex].Tag is EntityListItem item)
            {
                // name missing in this language (“!” in the first column): show the one of another language, greyed
                var fallback = _languages.Select(item.Label).Concat(item.Labels.Values).FirstOrDefault(l => !string.IsNullOrWhiteSpace(l));
                if (fallback == null) return;
                e.Value = fallback;
                e.CellStyle.ForeColor = UiTheme.TextSecondary;
                e.CellStyle.Font = UiTheme.Italic;
                e.FormattingApplied = true;
            }
        }

        private void GridEntities_SelectionChanged(object sender, EventArgs e)
        {
            if (_filling) return;
            var current = _gridEntities.CurrentRow?.Tag as EntityListItem;
            if (current == _selected) return;
            _selected = current;
            if (current != null) _loadFailed.Remove(current.LogicalName); // picked again by the user = try again
            FillDetailGrids();
            UpdateCommandState();
            // reading the labels waits until the table stays selected (arrow keys pass many tables)
            _detailTimer.Stop();
            if (current != null && CurrentDetails == null) _detailTimer.Start();
        }

        #endregion

        #region Detail tabs

        private void ShowDetails()
        {
            FillDetailGrids();
            if (_selected != null && CurrentDetails == null && !_loadFailed.Contains(_selected.LogicalName)) _ = LoadDetailsAsync(_selected.LogicalName);
        }

        /// <summary>Takes over a text that is still being typed (marks it as changed).</summary>
        private void CommitPendingEdit()
        {
            foreach (var grid in _grids.Values.Where(g => g.IsCurrentCellInEditMode))
            {
                try { grid.EndEdit(); }
                catch (InvalidOperationException) { /* grid is busy with its own cell change – it commits itself */ }
            }
        }

        /// <summary>
        /// Toolbars, the tab bar and empty panels do not take the focus, so the grid would stay in edit mode.
        /// Every click outside the detail grids therefore commits a text that is still being typed.
        /// </summary>
        private void CommitOnClick(Control control)
        {
            // the detail grids commit themselves; their cell editor is added/removed on every edit – hooking it
            // would end the edit on a click into the text and add another handler each time
            if (control is DataGridView grid && _grids.ContainsValue(grid)) return;
            control.MouseDown += (s, e) => CommitPendingEdit();
            if (control is ToolStrip strip)
            {
                // a click on a toolbar button does not raise the strip's MouseDown – only the item's
                foreach (ToolStripItem item in strip.Items) item.MouseDown += (s, e) => CommitPendingEdit();
                strip.ItemAdded += (s, e) => e.Item.MouseDown += (s2, e2) => CommitPendingEdit();
            }
            foreach (Control child in control.Controls) CommitOnClick(child);
            control.ControlAdded += (s, e) => CommitOnClick(e.Control);
        }

        private void FillDetailGrids()
        {
            // commit a cell that is being typed in BEFORE refilling, otherwise the input would be lost
            CommitPendingEdit();
            foreach (var area in Areas) FillGrid(area);
            UpdateDetailTitle();
            UpdateExplain();
        }

        private void FillGrid(ItemArea area)
        {
            var details = CurrentDetails;
            var search = _txtDetailSearch.Text.Trim();
            var grid = _grids[area];
            if (grid.IsCurrentCellInEditMode) grid.EndEdit();
            var all = details?.ItemsFor(area) ?? new List<TranslationItem>();
            var rows = area == ItemArea.Fields && details != null
                ? ColumnRows(details, search)
                : all.Where(i => i.Matches(search) && InScope(i))
                    .Where(i => !_btnOnlyMissing.Checked || i.IsMissingAny(_languages) || i.Dirty)
                    .Select(i => new DetailRow { Item = i })
                    .ToList();
            if (_sort.TryGetValue(area, out var sort)) rows = SortRows(grid, rows, sort.column, sort.ascending);
            SetRows(area, rows);
            UpdatePivotTitle(area);
        }

        private static DataGridViewColumnSortMode SortModeFor(ItemArea area) =>
            // child rows must stay directly under their column → the Columns tab is not sortable
            area == ItemArea.Fields ? DataGridViewColumnSortMode.NotSortable : DataGridViewColumnSortMode.Programmatic;

        private DetailRow RowAt(ItemArea area, int index) =>
            _rows.TryGetValue(area, out var rows) && index >= 0 && index < rows.Count ? rows[index] : null;

        private DetailRow RowAt(DataGridView grid, int index) => RowAt(AreaOf(grid), index);

        private ItemArea AreaOf(DataGridView grid) => _grids.First(p => p.Value == grid).Key;

        /// <summary>Shows new rows in a tab and keeps the current item and the scroll position.</summary>
        private void SetRows(ItemArea area, List<DetailRow> rows)
        {
            var grid = _grids[area];
            var current = RowAt(area, grid.CurrentCell?.RowIndex ?? -1);
            var currentColumn = grid.CurrentCell?.ColumnIndex ?? -1;
            var firstRow = grid.FirstDisplayedScrollingRowIndex;

            var wasFilling = _filling;
            _filling = true;
            try
            {
                grid.RowCount = 0; // only the number of rows changes – no row objects are built
                _rows[area] = rows;
                grid.RowCount = rows.Count;

                if (current != null)
                {
                    var index = rows.FindIndex(r => r.Item == current.Item && r.Parent == current.Parent);
                    if (index < 0) index = rows.FindIndex(r => r.Item == current.Item);
                    if (index >= 0 && currentColumn >= 0 && currentColumn < grid.ColumnCount && grid.Columns[currentColumn].Visible)
                        grid.CurrentCell = grid[currentColumn, index];
                }
                if (firstRow >= 0 && firstRow < grid.RowCount)
                {
                    try { grid.FirstDisplayedScrollingRowIndex = firstRow; } catch (InvalidOperationException) { }
                }
            }
            finally
            {
                _filling = wasFilling;
            }
            grid.Invalidate();
        }

        private void SortBy(ItemArea area, DataGridViewColumn column)
        {
            if (column.SortMode != DataGridViewColumnSortMode.Programmatic) return;
            CommitPendingEdit();
            var ascending = !(_sort.TryGetValue(area, out var sort) && sort.column == column.Name && sort.ascending);
            _sort[area] = (column.Name, ascending);
            FillGrid(area);
        }

        private List<DetailRow> SortRows(DataGridView grid, List<DetailRow> rows, string columnName, bool ascending)
        {
            if (!grid.Columns.Contains(columnName)) return rows;
            var column = grid.Columns[columnName];
            foreach (DataGridViewColumn c in grid.Columns) c.HeaderCell.SortGlyphDirection = SortOrder.None;
            column.HeaderCell.SortGlyphDirection = ascending ? SortOrder.Ascending : SortOrder.Descending;
            var keyed = rows.Select(r => (row: r, key: Convert.ToString(CellValue(r, column)) ?? string.Empty));
            // numbers (choice values) sort as numbers, everything else alphabetically
            var comparer = Comparer<string>.Create((a, b) =>
                long.TryParse(a, out var x) && long.TryParse(b, out var y) ? x.CompareTo(y) : StringComparer.CurrentCultureIgnoreCase.Compare(a, b));
            return (ascending ? keyed.OrderBy(k => k.key, comparer) : keyed.OrderByDescending(k => k.key, comparer)).Select(k => k.row).ToList();
        }

        /// <summary>Columns tab: one row per column, plus the places it appears when the column is expanded.</summary>
        private List<DetailRow> ColumnRows(EntityTranslations details, string search)
        {
            var visible = VisibleOccurrences;
            var rows = new List<DetailRow>();
            foreach (var item in details.FieldItems)
            {
                var isColumn = item.Kind == ItemKind.AttributeDisplayName;
                if (!InScope(item)) continue;
                if (!isColumn && !_btnShowDescriptions.Checked && !item.Dirty) continue;

                // the description is a child row unless it is shown as its own row anyway
                var occurrences = isColumn
                    ? details.OccurrencesOf(item.Attribute, visible).Where(o => !(o.Kind == ItemKind.AttributeDescription && _btnShowDescriptions.Checked) && InScope(o)).ToList()
                    : new List<TranslationItem>();
                if (!item.Matches(search) && !occurrences.Any(o => o.Matches(search))) continue;
                if (_btnOnlyMissing.Checked && !item.IsMissingAny(_languages) && !item.Dirty
                    && !occurrences.Any(o => o.CanEdit && (o.IsMissingAny(_languages) || o.Dirty))) continue;

                var expanded = isColumn && _expanded.Contains(ExpandKey(item));
                rows.Add(new DetailRow { Item = item, Occurrences = isColumn ? occurrences.Count : -1, Expanded = expanded });
                if (!expanded) continue;
                rows.AddRange(occurrences.Select(o => new DetailRow { Item = o, Parent = item }));
            }
            return rows;
        }

        private static string ExpandKey(TranslationItem column) => column.Entity + "." + column.Attribute;

        private HashSet<Occurrence> VisibleOccurrences =>
            new HashSet<Occurrence>(Enum.GetValues(typeof(Occurrence)).Cast<Occurrence>()
                .Where(o => !(_settings.HiddenOccurrences ?? new string[0]).Contains(o.ToString())));

        /// <summary>Expands/collapses the column of a row (a child row toggles its parent).</summary>
        private void ToggleExpand(int rowIndex, bool? expand = null)
        {
            var details = CurrentDetails;
            var row = RowAt(ItemArea.Fields, rowIndex);
            if (details == null || row == null) return;
            var item = row.Item;
            var column = row.Parent ?? (item.Kind == ItemKind.AttributeDisplayName
                ? item
                : details.FieldItems.FirstOrDefault(i => i.Kind == ItemKind.AttributeDisplayName && i.Attribute == item.Attribute));
            if (column == null) return;
            var key = ExpandKey(column);
            var open = expand ?? !_expanded.Contains(key);
            if (open) _expanded.Add(key); else _expanded.Remove(key);
            FillGrid(ItemArea.Fields);
            UpdateExplain();
        }

        private void SetAllExpanded(bool expand)
        {
            var details = CurrentDetails;
            if (details == null) return;
            var visible = VisibleOccurrences;
            foreach (var column in details.FieldItems.Where(i => i.Kind == ItemKind.AttributeDisplayName))
            {
                if (expand && details.OccurrencesOf(column.Attribute, visible).Count > 0) _expanded.Add(ExpandKey(column));
                else if (!expand) _expanded.Remove(ExpandKey(column));
            }
            FillGrid(ItemArea.Fields);
            UpdateExplain();
        }

        private void BuildExpandMenu()
        {
            _ddExpand.DropDownItems.Clear();
            _ddExpand.DropDownItems.Add("Expand all columns", null, (s, e) => SetAllExpanded(true));
            _ddExpand.DropDownItems.Add("Collapse all", null, (s, e) => SetAllExpanded(false));
            _ddExpand.DropDownItems.Add(new ToolStripSeparator());
            _ddExpand.DropDownItems.Add(new ToolStripMenuItem("Show under an expanded column:") { Enabled = false });
            var hidden = _settings.HiddenOccurrences ?? new string[0];
            foreach (var (kind, text) in new[]
                     {
                         (Occurrence.Forms, "Form labels (field label per form)"),
                         (Occurrence.Choices, "Choice values (local and global)"),
                         (Occurrence.Description, "Description (tooltip)"),
                         (Occurrence.Relationship, "“Related” menu label (lookup columns)"),
                         (Occurrence.Views, "Views using the column (info only)")
                     })
            {
                var item = new ToolStripMenuItem(text) { CheckOnClick = true, Checked = !hidden.Contains(kind.ToString()), Tag = kind };
                item.CheckedChanged += (s, e) =>
                {
                    _settings.HiddenOccurrences = _ddExpand.DropDownItems.OfType<ToolStripMenuItem>()
                        .Where(i => i.Tag is Occurrence && !i.Checked).Select(i => i.Tag.ToString()).ToArray();
                    _settings.Save(typeof(TranslationManagerPlugin));
                    FillGrid(ItemArea.Fields);
                    UpdateExplain();
                };
                _ddExpand.DropDownItems.Add(item);
            }
            UiTheme.ApplyMenu(_ddExpand);
        }

        private int TopLevelRows(ItemArea area) => _rows.TryGetValue(area, out var rows) ? rows.Count(r => !r.IsChild) : 0;

        private void UpdatePivotTitle(ItemArea area)
        {
            var details = CurrentDetails;
            var items = details == null ? new List<TranslationItem>()
                : area == ItemArea.Fields ? details.FieldItems.Concat(details.RelationshipItems).ToList() : details.ItemsFor(area);
            var dirty = items.Any(i => i.Dirty);
            _pivot.SetText((int)area, details == null ? AreaTitle(area) : $"{AreaTitle(area)} ({TopLevelRows(area)}){(dirty ? " ●" : "")}");
        }

        /// <summary>What a cell shows – asked by the grid only for the cells on screen.</summary>
        private static object CellValue(DetailRow row, DataGridViewColumn column)
        {
            var item = row.Item;
            if (column.Tag is int lcid) return item.Get(lcid);
            if (column.Name == ExpandColumn) return row.Occurrences > 0 ? (row.Expanded ? "▾ " : "▸ ") + row.Occurrences : null;
            if (row.IsChild)
            {
                var (where, what, detail) = ChildInfo(item);
                switch (column.Name)
                {
                    case "info1": return "   ↳ " + where;
                    case "info2": return what;
                    case "info3": return detail;
                }
                return null;
            }
            switch (column.Name)
            {
                case "info1": return item.Info1;
                case "info2": return item.Info2;
                case "info3": return item.Info3;
            }
            return null;
        }

        /// <summary>Texts for a child row under an expanded column.</summary>
        private static (string where, string what, string detail) ChildInfo(TranslationItem item)
        {
            switch (item.Kind)
            {
                case ItemKind.FormCell:
                    return ($"Form “{item.FormName}” ({item.FormType})", item.ElementKind == "Field" ? "Field label" : item.ElementKind + " label", "form only");
                case ItemKind.OptionLabel:
                case ItemKind.StateLabel:
                case ItemKind.BooleanLabel:
                    return ($"Choice value {item.Info2}", item.GlobalOptionSet != null ? "Global choice " + item.GlobalOptionSet : "Local choice",
                        item.GlobalOptionSet != null ? "all tables!" : item.Kind == ItemKind.StateLabel ? "Status" : item.Kind == ItemKind.BooleanLabel ? "Yes/No" : "");
                case ItemKind.AttributeDescription:
                    return ("Description", "Tooltip", "");
                case ItemKind.RelationshipLabel:
                    return ($"“Related” menu on {item.ReferencedEntity}", item.RelationshipName, item.MenuBehavior);
                case ItemKind.ViewUsage:
                    return ($"View “{item.ViewName}”", item.ViewType, "info only");
                default:
                    return (item.Info1, item.Info2, item.Info3);
            }
        }

        /// <summary>
        /// The same text can be shown in several rows/tabs (e.g. a form label under its column and in the Forms tab).
        /// The grids read the values from the items, so a repaint is enough.
        /// </summary>
        private void RepaintGrids()
        {
            foreach (var grid in _grids.Values) grid.Invalidate();
        }

        private string CellTooltip(TranslationItem item, int lcid)
        {
            if (!item.CanEdit) return "Locked: " + item.ReadOnlyReason;
            if (item.IsSaving(lcid)) return $"Saving “{item.Get(lcid)}” … – you can keep editing other cells.";
            if (item.Error != null && item.IsDirty(lcid)) return "Error on save: " + item.Error;
            if (item.IsDirty(lcid)) return $"Staged. Saved value: “{item.GetOriginal(lcid)}”";
            if (item.IsMissing(lcid, _languages)) return $"{Languages.Name(lcid)} text is missing – double-click or F2 to add it.";
            return "Double-click or F2 to edit.";
        }

        private void UpdateDetailTitle()
        {
            if (_selected == null) { _lblDetailTitle.Text = "Select a table on the left"; return; }
            var label = _languages.Select(_selected.Label).FirstOrDefault(l => !string.IsNullOrEmpty(l));
            var name = string.IsNullOrEmpty(label) ? _selected.LogicalName : $"{label} ({_selected.LogicalName})";
            _lblDetailTitle.Text = CurrentDetails != null ? $"Labels: {name}"
                : _loadFailed.Contains(_selected.LogicalName) ? $"Labels: {name} – could not be read (see the log; “Reload table” tries again)"
                : $"Labels: {name} – loading …";
        }

        private void UpdateExplain()
        {
            var grid = ActiveGrid;
            var cell = grid.CurrentCell;
            var item = cell != null ? RowAt(ActiveArea, cell.RowIndex)?.Item : null;
            if (item == null)
            {
                _lblExplainTitle.Text = "What am I changing – and where?";
                _txtExplain.Text = "Click a cell in a language column. This box then tells you which text it is, where Dataverse stores it, where users see it and what happens when you save.\n\n" +
                                   "Colours: yellow = changed (not saved yet) · blue = being saved · pink = translation missing · grey = locked · red = error on save.\n" +
                                   "While saving you can keep editing – new changes go with the next save.\n" +
                                   "Use “Languages” in the toolbar to show and edit more languages.";
                return;
            }
            var lcid = grid.Columns[cell.ColumnIndex].Tag is int l ? l : 0;
            var (title, body) = TranslationExplainer.Explain(item, lcid, CurrentDetails, _env?.Name ?? "?", _languages);
            _lblExplainTitle.Text = title;
            _txtExplain.Text = body;
        }

        private void DetailGrid_CellFormatting(object sender, DataGridViewCellFormattingEventArgs e)
        {
            if (e.RowIndex < 0) return;
            var grid = (DataGridView)sender;
            var row = RowAt(grid, e.RowIndex);
            if (row == null) return;
            var item = row.Item;
            var column = grid.Columns[e.ColumnIndex];
            var isChild = row.IsChild;
            if (!(column.Tag is int lcid))
            {
                if (column.Name == ExpandColumn)
                {
                    e.CellStyle.ForeColor = UiTheme.Accent;
                    e.CellStyle.Font = UiTheme.Bold;
                    e.CellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
                    if (isChild) e.CellStyle.BackColor = e.CellStyle.SelectionBackColor = UiTheme.SurfaceAlt;
                    return;
                }
                if (isChild)
                {
                    // child row: "↳ where it appears", visually set apart from the columns
                    e.CellStyle.BackColor = UiTheme.SurfaceAlt;
                    e.CellStyle.SelectionBackColor = UiTheme.SelectedOf(UiTheme.SurfaceAlt);
                    e.CellStyle.ForeColor = column.Name == "info3" && item.GlobalOptionSet != null ? UiTheme.WarnText : UiTheme.TextSecondary;
                    return;
                }
                if (column.Name == "info1" && item.Area == ItemArea.Fields) e.CellStyle.Font = UiTheme.Mono;
                else if (column.Name != "info1") e.CellStyle.ForeColor = UiTheme.TextSecondary;
                if (item.Area == ItemArea.Options && item.GlobalOptionSet != null && column.Name == "info3") e.CellStyle.ForeColor = UiTheme.WarnText;
                return;
            }

            Color back;
            var fore = UiTheme.TextPrimary;
            if (!item.CanEdit)
            {
                back = UiTheme.SurfaceAlt;
                fore = UiTheme.TextDisabled;
            }
            else if (item.IsSaving(lcid)) back = UiTheme.SavingBack;
            else if (item.Error != null && item.IsDirty(lcid)) back = UiTheme.ErrorBack;
            else if (item.IsDirty(lcid)) back = UiTheme.PendingBack;
            else if (item.IsMissing(lcid, _languages)) back = UiTheme.MissingTranslationBack;
            else back = UiTheme.Surface;

            e.CellStyle.BackColor = back;
            e.CellStyle.ForeColor = fore;
            e.CellStyle.SelectionBackColor = UiTheme.SelectedOf(back);
            e.CellStyle.SelectionForeColor = fore;
        }

        private void DetailGrid_CellBeginEdit(object sender, DataGridViewCellCancelEventArgs e)
        {
            var grid = (DataGridView)sender;
            var item = RowAt(grid, e.RowIndex)?.Item;
            if (!(grid.Columns[e.ColumnIndex].Tag is int) || item == null)
            {
                e.Cancel = true;
                return;
            }
            if (!item.CanEdit)
            {
                e.Cancel = true;
                SetStatus("Locked: " + item.ReadOnlyReason);
            }
        }

        /// <summary>A typed text was committed (VirtualMode: the grid hands it over, the item holds the value).</summary>
        private void DetailGrid_CellValuePushed(ItemArea area, DataGridViewCellValueEventArgs e)
        {
            var grid = _grids[area];
            var item = RowAt(area, e.RowIndex)?.Item;
            if (item == null || !(grid.Columns[e.ColumnIndex].Tag is int lcid)) return;
            var text = (e.Value as string ?? string.Empty).Trim();

            if (text.Length == 0 && !item.AllowEmpty && item.GetOriginal(lcid).Length > 0)
            {
                // the cell shows the item's value again on the next paint
                grid.InvalidateCell(e.ColumnIndex, e.RowIndex);
                SetStatus("A name cannot be empty – input reverted.");
                return;
            }

            if (text == item.Get(lcid)) return;
            item.Set(lcid, text);
            item.Error = null;

            RepaintGrids(); // same text shown elsewhere (e.g. form label under a column and in the Forms tab)
            foreach (var a in Areas) UpdatePivotTitle(a);
            RefreshEntityListRow(item.Entity);
            UpdatePendingCount();
            UpdateExplain();
        }

        #endregion

        #region Solutions, export/import, copy to other environments

        private void RebuildSolutionMenu()
        {
            Menus.FillSolutionMenu(_ddSolution, _solutions, _scope?.Solution, _settings.ChoiceFor(_env?.Url)?.Solutions,
                _addToSolution, SelectSolution, add => _addToSolution = add);
        }

        /// <summary>Remembers the tables / solution of this environment for the next start (nothing is loaded automatically then).</summary>
        private void Remember(Action<ToolSettings, string> change)
        {
            if (_env == null) return;
            change(_settings, _env.Url);
            _settings.Save(typeof(TranslationManagerPlugin));
        }

        /// <summary>Status after connecting: points to the last choice in this environment.</summary>
        private string ConnectedHint()
        {
            var choice = _settings.ChoiceFor(_env?.Url);
            var last = choice != null && choice.SolutionActive && choice.Solutions.Count > 0
                ? _solutions?.FirstOrDefault(s => s.Id == choice.Solutions[0]) : null;
            if (last != null)
                return $"Connected – last time you worked with the solution “{last.FriendlyName}”: Solution → Recently used. Or enter tables and click Load tables.";
            return choice?.Tables != null
                ? "Connected – “Tables:” shows your last choice in this environment (empty = all). Click Load tables, or pick a Solution."
                : "Connected – enter tables (empty = all) or pick a Solution, then click Load tables.";
        }

        private async void SelectSolution(SolutionInfo solution)
        {
            if (_saving)
            {
                SetStatus("The solution can be changed once the running save has finished.");
                return;
            }
            if (_busy) return;
            if (solution == null)
            {
                _scope = null;
                RebuildSolutionMenu();
                if (Service == null) ExecuteMethod(LoadEntities);
                else await LoadTablesAsync(false);
                return;
            }
            var svc = Service;
            try
            {
                // remembered per connection – choosing the same solution again is instant
                if (!_scopeCache.TryGetValue(solution.Id, out var scope))
                {
                    var watch = Stopwatch.StartNew();
                    using (BeginOperation($"Reading the solution “{solution.FriendlyName}” …", ContentArea,
                               "Which tables, columns, choices and forms belong to it. Read once – choosing it again is instant."))
                    {
                        scope = await Task.Run(() => Solutions.ResolveScope(svc, solution));
                    }
                    _scopeCache[solution.Id] = scope;
                    _log.Info($"Solution components read in {watch.Elapsed.TotalSeconds:0.0} s.");
                }
                if (svc != Service) return;
                _scope = scope;
                Remember((s, url) => s.RememberSolution(url, solution.Id));
                _log.Info($"Solution “{solution.FriendlyName}”: {scope.Entities.Count} table(s), {scope.Attributes.Count} single column(s)"
                          + (solution.IsManaged ? " – managed: filter only." : _addToSolution ? " – saved changes are added to it." : "."));
                _txtFilter.Text = string.Empty;
                RebuildSolutionMenu();
                // tables read before (e.g. all, or another solution) come from memory – only missing ones are read
                await LoadTablesAsync(false);
                FillDetailGrids();
            }
            catch (Exception ex)
            {
                _log.Error($"Reading solution “{solution.FriendlyName}” failed: {MetadataHelper.ErrorText(ex)}");
            }
        }

        /// <summary>Solution filter: is this text part of the selected solution?</summary>
        private bool InScope(TranslationItem item)
        {
            if (_scope == null) return true;
            switch (item.Kind)
            {
                case ItemKind.EntityDisplayName:
                case ItemKind.EntityPluralName:
                case ItemKind.EntityDescription:
                    return _scope.ContainsEntity(item.Entity);
                case ItemKind.FormTab:
                case ItemKind.FormSection:
                case ItemKind.FormCell:
                    return _scope.ContainsComponent(item.Entity, item.FormId);
                case ItemKind.RelationshipLabel:
                    return _scope.ContainsComponent(item.Entity, item.ComponentId) || _scope.ContainsAttribute(item.Entity, item.Attribute);
                case ItemKind.OptionLabel:
                case ItemKind.StateLabel:
                case ItemKind.BooleanLabel:
                    return (item.GlobalOptionSet != null && _scope.ComponentIds.Contains(item.ComponentId))
                           || item.UsedByAttributes.Any(a => _scope.ContainsAttribute(item.Entity, a));
                default:
                    return _scope.ContainsAttribute(item.Entity, item.Attribute);
            }
        }

        private void RebuildCopyMenu()
        {
            _ddCopy.DropDownItems.Clear();
            var add = new ToolStripMenuItem("+ Add environment…") { ToolTipText = "Connect another environment (e.g. TEST or PROD) to compare with and copy to." };
            add.Click += (s, e) => ExecuteMethod(AddEnvironment);
            _ddCopy.DropDownItems.Add(add);

            var targets = AdditionalConnectionDetails.Where(d => ConnectionDetail == null || d.ConnectionId != ConnectionDetail.ConnectionId).ToList();
            if (targets.Count > 0) _ddCopy.DropDownItems.Add(new ToolStripSeparator());
            foreach (var target in targets)
            {
                var menu = new ToolStripMenuItem("→ " + target.ConnectionName);
                menu.DropDownItems.Add("Compare and copy the current table…", null, (s, e) => CopyToEnvironment(target, false));
                menu.DropDownItems.Add("Compare and copy all loaded tables…", null, (s, e) => CopyToEnvironment(target, true));
                menu.DropDownItems.Add(new ToolStripSeparator());
                menu.DropDownItems.Add("Remove this environment", null, (s, e) => RemoveAdditionalOrganization(target));
                _ddCopy.DropDownItems.Add(menu);
            }
            UiTheme.ApplyMenu(_ddCopy);
        }

        private int PreferredLanguage => _languages.Count > 0 ? _languages[0] : _envLanguages?.Base ?? 1033;

        private List<string> VisibleTables() =>
            _gridEntities.Rows.Cast<DataGridViewRow>().Select(r => (r.Tag as EntityListItem)?.LogicalName).Where(n => n != null).ToList();

        /// <summary>Reads the labels of tables that are not loaded yet (one after the other, in the background).</summary>
        private async Task<bool> EnsureLoadedAsync(IList<string> tables)
        {
            var missing = tables.Where(t => !_details.ContainsKey(t)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (missing.Count == 0) return true;
            var svc = Service;
            var preferred = PreferredLanguage;
            try
            {
                using (var operation = BeginOperation($"Reading the labels of {missing.Count} table(s) …", ContentArea, "Starting …"))
                {
                    for (var i = 0; i < missing.Count; i++)
                    {
                        var name = missing[i];
                        SetStatus($"Reading labels {i + 1}/{missing.Count}: {name} …");
                        operation.Update($"Table {i + 1} of {missing.Count}: {name}");
                        var details = await Task.Run(() => TranslationService.LoadEntity(svc, name, preferred));
                        if (svc != Service) return false;
                        _details[name] = details;
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                _log.Error("Reading labels failed: " + MetadataHelper.ErrorText(ex));
                return false;
            }
        }

        private async void ExportLabels(bool allTables)
        {
            if (Service == null)
            {
                ExecuteMethod(LoadEntities);
                return;
            }
            if (!CanTransfer()) return;
            var tables = allTables ? VisibleTables() : _selected != null ? new List<string> { _selected.LogicalName } : new List<string>();
            if (tables.Count == 0)
            {
                MessageBox.Show(this, "Select a table first.", "Export", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (allTables && tables.Count > 20 && !Dialogs.Confirm(this,
                    $"Export {tables.Count} tables? Each table is read from Dataverse first (about 1–3 s per table, in the background).", "Export", false)) return;

            string path;
            using (var dialog = new SaveFileDialog
            {
                Filter = "CSV for Excel (*.csv)|*.csv|JSON for AI tools (*.json)|*.json",
                FileName = $"translations-{(tables.Count == 1 ? tables[0] : _scope?.Solution.UniqueName ?? "tables")}-{_env?.Name}-{DateTime.Now:yyyyMMdd}"
            })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                path = dialog.FileName;
            }
            await ExportToFileAsync(tables, path);
        }

        /// <summary>Reads missing tables, then collects and writes the texts in the background. Returns the number of texts (-1 = failed).</summary>
        internal async Task<int> ExportToFileAsync(IList<string> tables, string path)
        {
            _busy = true; // no reload/save/solution switch meanwhile – the texts are read in the background
            UpdateCommandState();
            try
            {
                if (!await EnsureLoadedAsync(tables)) return -1;
                var sources = tables.Where(_details.ContainsKey).Select(t => _details[t]).ToList();
                var languages = _languages.ToList();
                var envName = _env?.Name;
                var count = 0;
                using (BeginOperation($"Exporting {tables.Count} table(s) …", ContentArea, "Writing " + System.IO.Path.GetFileName(path)))
                {
                    // collecting + writing in the background: thousands of texts would freeze XrmToolBox
                    await Task.Run(() =>
                    {
                        var items = sources.SelectMany(d => d.Translatable).Where(InScope).ToList();
                        count = items.Count;
                        if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                            TranslationTransfer.ExportJson(path, items, languages, envName);
                        else
                            TranslationTransfer.ExportCsv(path, items, languages);
                    });
                }
                _log.Success($"Exported {count} text(s) of {tables.Count} table(s) in {string.Join(", ", languages.Select(Languages.Name))} to {path}");
                SetStatus("Export done – translate the file (Excel or an AI tool), then use “Import translations”.");
                return count;
            }
            catch (Exception ex)
            {
                _log.Error("Export failed: " + MetadataHelper.ErrorText(ex));
                return -1;
            }
            finally
            {
                _busy = false;
                UpdateCommandState();
            }
        }

        /// <summary>Result of comparing an import file with the current labels.</summary>
        internal sealed class ImportComparison
        {
            public List<LabelChange> Changes;
            public int Unknown, Locked;
        }

        /// <summary>Reads the file, reads missing tables and compares – all heavy work in the background. Null = failed/empty (already told the user).</summary>
        internal async Task<ImportComparison> CompareFileAsync(string path)
        {
            var svc = Service;
            _busy = true; // no reload/save/solution switch while the file is compared
            UpdateCommandState();
            try
            {
                List<ImportRow> rows;
                try
                {
                    using (BeginOperation("Reading " + System.IO.Path.GetFileName(path) + " …", ContentArea, "Reading the translations in the file."))
                        rows = await Task.Run(() => TranslationTransfer.Read(path));
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, MetadataHelper.ErrorText(ex), "Import", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return null;
                }
                if (rows.Count == 0)
                {
                    MessageBox.Show(this, "The file contains no rows.", "Import", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return null;
                }

                var tables = rows.Select(r => string.IsNullOrEmpty(r.Table) ? r.Key.Split('|')[0] : r.Table).Where(t => !string.IsNullOrEmpty(t)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (!await EnsureLoadedAsync(tables) || svc != Service) return null;

                var sources = _details.Values.ToList();
                var installed = (_envLanguages?.All ?? _languages).ToList();
                ImportComparison result;
                using (BeginOperation($"Comparing {rows.Count} row(s) with the current labels …", ContentArea, "The differences are shown afterwards."))
                {
                    result = await Task.Run(() =>
                    {
                        var itemsByKey = sources.SelectMany(d => d.Translatable).GroupBy(TranslationTransfer.KeyOf).ToDictionary(g => g.Key, g => g.First());
                        var changes = TranslationTransfer.Diff(rows, itemsByKey, installed, out var unknown, out var locked);
                        return new ImportComparison { Changes = changes, Unknown = unknown, Locked = locked };
                    });
                }
                return svc == Service ? result : null;
            }
            catch (Exception ex)
            {
                _log.Error("Import failed: " + MetadataHelper.ErrorText(ex));
                return null;
            }
            finally
            {
                _busy = false;
                UpdateCommandState();
            }
        }

        /// <summary>Export/import read all texts – not while a save writes them or a load replaces them.</summary>
        private bool CanTransfer()
        {
            if (!_saving && !_busy) return true;
            SetStatus("Please wait until the running save/load has finished.");
            return false;
        }

        private async void ImportLabels()
        {
            if (Service == null)
            {
                ExecuteMethod(LoadEntities);
                return;
            }
            if (!CanTransfer()) return;
            string path;
            using (var dialog = new OpenFileDialog { Filter = "Translations (*.csv;*.json)|*.csv;*.json|All files (*.*)|*.*" })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                path = dialog.FileName;
            }

            // reading, parsing and comparing in the background – big files would freeze XrmToolBox
            var comparison = await CompareFileAsync(path);
            if (comparison == null) return;
            var changes = comparison.Changes;
            var unknown = comparison.Unknown;
            var locked = comparison.Locked;
            var notes = (unknown > 0 ? $" {unknown} row(s) not found in this environment." : "") + (locked > 0 ? $" {locked} locked text(s) skipped." : "");
            var real = changes.Count(c => !c.WhitespaceOnly);
            var spaces = changes.Count - real;
            if (real == 0 && spaces == 0)
            {
                MessageBox.Show(this, $"No differences – the file matches the current labels.{notes}", "Import", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (real == 0 && MessageBox.Show(this,
                    $"No translation changes – the file matches the current labels.{notes}\n\n" +
                    $"Only {spaces} text(s) differ by a space: in Dynamics they have a space at the start or end (e.g. “{SpaceMark}Name”), " +
                    "in the file not (Excel and AI tools drop such spaces). The words are the same.\n\n" +
                    "Show them, so you can remove these spaces in Dynamics if you want?",
                    "Import", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

            var info = (real > 0
                           ? $"{real} text(s) in the file differ from the current labels (ticked).{notes} Untick what you do not want. "
                           : $"No translation changes.{notes} ") +
                       (spaces > 0
                           ? $"\n{spaces} row(s) in orange at the end: only a space differs ({SpaceMark} = a space). In Dynamics the text has a space at the start or end, the file not – " +
                             "the words are the same. Not ticked = nothing changes; tick them only to remove these spaces in Dynamics. "
                           : "") +
                       "\nStaged texts turn yellow – you can review them table → column → form, then save (or stage and save at once).";
            var (selected, action) = ShowChangePreview($"Import – {System.IO.Path.GetFileName(path)}", info,
                changes, "Current", "From file", new[] { "Stage selected", "Stage selected and save" });
            if (selected.Count == 0) return;

            foreach (var change in selected)
            {
                change.Item.Set(change.Lcid, change.NewValue);
                change.Item.Error = null;
            }
            var hidden = selected.Select(c => c.Lcid).Distinct().Where(l => !_languages.Contains(l)).ToList();
            FillEntityGrid();
            FillDetailGrids();
            UpdatePendingCount();
            _log.Success($"Import: {selected.Count} text(s) staged (yellow) from {System.IO.Path.GetFileName(path)}."
                         + (hidden.Count > 0 ? $" Also staged in languages not shown: {string.Join(", ", hidden.Select(Languages.Name))}." : ""));
            if (action == "Stage selected and save") SaveChanges();
        }

        private const string SpaceMark = "[space]";

        /// <summary>Leading/trailing spaces written out as [space], so “ Name” and “Name” can be told apart.</summary>
        private static string ShowSpaces(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            string Marks(int count) => string.Concat(Enumerable.Repeat(SpaceMark, count));
            var start = text.Length - text.TrimStart().Length;
            if (start == text.Length) return Marks(text.Length);
            var end = text.Length - text.TrimEnd().Length;
            return Marks(start) + text.Substring(start, text.Length - start - end) + Marks(end);
        }

        private static GridDialog BuildChangePreview(string title, string info, List<LabelChange> changes, string oldHeader, string newHeader, string[] actions)
        {
            var dialog = new GridDialog(title, info, new[] { "Table", "Type", "*Where", "Language", "*" + oldHeader, "*" + newHeader }, true);
            foreach (var change in changes.OrderBy(c => c.WhitespaceOnly).ThenBy(c => c.Item.Entity).ThenBy(c => (int)c.Item.Area)
                         .ThenBy(c => TranslationTransfer.WhereText(c.Item)).ThenBy(c => c.Lcid))
            {
                // spaces-only differences are an optional clean-up, never ticked by default; [space] makes the space visible
                dialog.AddRow(change, !change.WhitespaceOnly, change.Item.Entity,
                    change.WhitespaceOnly ? "Only spaces differ" : TranslationTransfer.TypeText(change.Item),
                    TranslationTransfer.WhereText(change.Item), Languages.Name(change.Lcid),
                    change.WhitespaceOnly ? ShowSpaces(change.OldValue) : change.OldValue,
                    change.WhitespaceOnly ? ShowSpaces(change.NewValue) + "   (space removed)" : change.NewValue);
            }
            dialog.RowColors = tag => tag is LabelChange c && c.WhitespaceOnly ? (UiTheme.WarnBack, UiTheme.WarnText) : ((Color, Color)?)null;
            for (var i = 0; i < actions.Length; i++) dialog.AddButton(actions[i], true, null, i == 0);
            dialog.AddSelectionButtons();
            return dialog;
        }

        /// <summary>Preview of label changes with check boxes; returns the ticked changes and the clicked action.</summary>
        private (List<LabelChange> selected, string action) ShowChangePreview(string title, string info, List<LabelChange> changes,
            string oldHeader, string newHeader, string[] actions)
        {
            using (var dialog = BuildChangePreview(title, info, changes, oldHeader, newHeader, actions))
            {
                if (dialog.ShowDialog(this) != DialogResult.OK || dialog.ChosenAction == null) return (new List<LabelChange>(), null);
                return (dialog.CheckedTags.Cast<LabelChange>().ToList(), dialog.ChosenAction);
            }
        }

        private async void CopyToEnvironment(ConnectionDetail target, bool allTables)
        {
            if (_saving || _busy)
            {
                SetStatus("Please wait until the running save/load has finished.");
                return;
            }
            var tables = allTables
                ? _details.Keys.Where(t => _scope == null || _scope.ContainsEntity(t)).ToList()
                : _selected != null ? new List<string> { _selected.LogicalName } : new List<string>();
            if (tables.Count == 0)
            {
                MessageBox.Show(this, "Select a table first (“all loaded tables” = every table you opened in this session).", "Copy", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (!await EnsureLoadedAsync(tables)) return;

            IOrganizationService targetService;
            try
            {
                // signing in to the other environment can take a while – XrmToolBox stays responsive
                using (BeginOperation($"Connecting to {target.ConnectionName} …", ContentArea, "Signing in to the other environment."))
                {
                    targetService = await DataverseConnections.ConnectAsync(target);
                }
            }
            catch (Exception ex)
            {
                _log.Error($"No connection to {target.ConnectionName}: {MetadataHelper.ErrorText(ex)}");
                return;
            }
            if (targetService == null)
            {
                _log.Error($"No connection to {target.ConnectionName}.");
                return;
            }
            var targetEnv = new DataverseEnvironment(target, targetService, false);
            var languages = _languages.ToList();
            var sources = tables.Select(t => _details[t]).ToList();
            var unsaved = sources.Sum(s => s.All.Count(i => i.Dirty));
            var preferred = PreferredLanguage;
            var changes = new List<LabelChange>();
            var problems = new List<string>();

            using (BeginOperation($"Comparing {tables.Count} table(s) with {targetEnv.Name} …", ContentArea,
                       "Reading the labels in the other environment – the differences are shown afterwards."))
            {
                await Task.Run(() =>
                {
                    var service = MetadataHelper.ForBackgroundWork(targetService, out var owned);
                    try
                    {
                        foreach (var source in sources)
                        {
                            try
                            {
                                var other = TranslationService.LoadEntity(service, source.LogicalName, preferred);
                                changes.AddRange(TranslationTransfer.Compare(source, other, languages));
                            }
                            catch (Exception ex)
                            {
                                problems.Add($"{source.LogicalName}: {MetadataHelper.ErrorText(ex)}");
                            }
                        }
                    }
                    finally
                    {
                        owned?.Dispose();
                    }
                });
            }
            foreach (var problem in problems) _log.Warn($"[{targetEnv.Name}] {problem}");
            changes = changes.Where(c => InScope(c.Item)).ToList();
            if (changes.Count == 0)
            {
                MessageBox.Show(this, $"No differences: {targetEnv.Name} already has the same saved texts in {string.Join(", ", languages.Select(Languages.Name))}.",
                    "Copy", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            var info = $"{changes.Count} saved text(s) differ between {_env?.Name} and {targetEnv.Name} ({string.Join(", ", languages.Select(Languages.Name))}). " +
                       $"Ticked texts are written to {targetEnv.Name}" + (_btnPublish.Checked ? " and published." : ".") +
                       (unsaved > 0 ? $" Note: {unsaved} unsaved change(s) in {_env?.Name} are not copied – save them first." : "");
            var (selected, _) = ShowChangePreview($"Copy {_env?.Name} → {targetEnv.Name}", info, changes,
                $"Current ({targetEnv.Name})", $"New (from {_env?.Name})", new[] { $"Copy selected to {targetEnv.Name}" });
            if (selected.Count == 0) return;

            foreach (var change in selected) change.Item.Set(change.Lcid, change.NewValue);
            var items = selected.Select(c => c.Item).Distinct().ToList();
            var plan = TranslationService.BuildPlan(items);
            if (!Dialogs.Confirm(this, $"Write {selected.Count} text(s) with {plan.Count} request(s) to “{targetEnv.Name}”" +
                                       (_btnPublish.Checked ? " and publish the affected components?" : "?") +
                                       (targetEnv.LooksLikeProduction ? "\n\n⚠ This looks like a PRODUCTION environment." : ""),
                    "Copy to " + targetEnv.Name, targetEnv.LooksLikeProduction))
            {
                foreach (var item in items) item.Snapshot = null;
                return;
            }
            await RunPlanAsync(targetService, targetEnv, plan, items, _btnPublish.Checked, null, false);
        }

        #endregion

        #region Saving

        private IEnumerable<TranslationItem> AllDirty() => _details.Values.SelectMany(d => d.All).Where(i => i.Dirty);

        private async void SaveChanges()
        {
            if (_saving || _busy || Service == null) return;
            CommitPendingEdit();

            var dirty = AllDirty().ToList();
            if (dirty.Count == 0)
            {
                SetStatus("Nothing to save.");
                return;
            }

            var plan = TranslationService.BuildPlan(dirty);
            var globals = dirty.Where(i => i.GlobalOptionSet != null).Select(i => i.GlobalOptionSet).Distinct().ToList();
            var managed = dirty.Count(i => i.IsManaged || (i.EntityIsManaged && i.Area != ItemArea.Forms));
            var forms = dirty.Where(i => i.Area == ItemArea.Forms).Select(i => i.FormId).Distinct().Count();
            var languages = dirty.SelectMany(i => i.DirtyLanguages).Distinct().Select(Languages.Name);
            var publish = _btnPublish.Checked;
            var solution = SolutionForSave;

            var text = $"Save {dirty.Count} changed text(s) in “{_env.Name}”?\n\n" +
                       $"• Table names: {dirty.Count(i => i.Area == ItemArea.Entity)}\n" +
                       $"• Column names/descriptions: {dirty.Count(i => i.Area == ItemArea.Fields)}\n" +
                       $"• Choice values: {dirty.Count(i => i.Area == ItemArea.Options)}\n" +
                       $"• Form labels: {dirty.Count(i => i.Area == ItemArea.Forms)} on {forms} form(s)\n" +
                       $"• Languages: {string.Join(", ", languages)}\n" +
                       $"→ {plan.Count} request(s), tables: {string.Join(", ", dirty.Select(i => i.Entity).Distinct())}" +
                       (globals.Count > 0 ? $"\n\n⚠ Global choices (apply to ALL tables using them): {string.Join(", ", globals)}" : "") +
                       (managed > 0 ? $"\n\nNote: {managed} text(s) come from managed solutions → saved as an unmanaged customization (active layer)." : "") +
                       (_env.LooksLikeProduction ? "\n\n⚠ This looks like a PRODUCTION environment." : "") +
                       (publish ? "\n\nAfterwards only the affected components are published once." : "\n\nNothing will be published – changes show up only after publishing.") +
                       (solution != null ? $"\n\nThe changed components are added to the solution “{_scope.Solution.FriendlyName}”." : "") +
                       "\n\nSaving runs in the background – you can keep working.";
            if (!Dialogs.Confirm(this, text, "Save labels", _env.LooksLikeProduction || globals.Count > 0))
            {
                foreach (var item in dirty) item.Snapshot = null;
                return;
            }

            // From here on you can keep working: the snapshots are what gets written,
            // anything you change meanwhile stays yellow and goes with the next save.
            await RunPlanAsync(Service, _env, plan, dirty, publish, solution, true);
        }

        private string SolutionForSave =>
            _scope != null && !_scope.Solution.IsManaged && _addToSolution ? _scope.Solution.UniqueName : null;

        /// <summary>Runs a save plan in the background – for the main environment or a "Copy to" target.</summary>
        private async Task RunPlanAsync(IOrganizationService svc, DataverseEnvironment env, List<TranslationService.SaveOperation> plan,
            List<TranslationItem> dirty, bool publish, string solution, bool isMain)
        {
            var envName = env?.Name ?? "?";
            var envUrl = env?.Url;
            _saving = true;
            UpdateCommandState();
            if (isMain) RefreshDetailVisuals();
            var total = plan.Count + (publish ? 1 : 0);
            int done = 0, failed = 0;
            // coloured strip under the toolbar: obvious that a save runs, and that you can keep working
            var activity = _activity.Begin($"Saving {dirty.Count} text(s) in {envName} … you can keep working.", true, out var report);
            report($"Saving in {envName}: 0 of {total} step(s) … you can keep working.", 0, Math.Max(1, total));

            var progress = new Progress<SaveProgress>(p =>
            {
                p.Apply?.Invoke(); // model updates always on the UI thread
                if (!p.IsStep)
                {
                    _lblStatus.Text = p.Message;
                    report($"{envName}: {p.Message}", done, Math.Max(1, total));
                    if (p.Success) _log.Info(p.Message); else _log.Error(p.Message);
                    return;
                }
                done++;
                if (!p.Success) failed++;
                _lblStatus.Text = $"[{envName}] Saving {done}/{total} – {p.Message}  (you can keep working)";
                report($"Saving in {envName}: {done} of {total} – {p.Message}   (you can keep working)", done, Math.Max(1, total));
                if (p.Success) _log.Success($"[{envName}] {p.Message}"); else _log.Error($"[{envName}] {p.Message}");
                // pending count + colours: coalesced (a save can have thousands of steps)
                _visualsMain |= isMain;
                if (!_visualTimer.Enabled) _visualTimer.Start();
            });

            var sw = Stopwatch.StartNew();
            _log.Info($"[{envName}] Saving {dirty.Count} text(s) with {plan.Count} request(s) in the background – you can keep working.");
            try
            {
                await Task.Run(() =>
                {
                    // own connection: loading other tables meanwhile is not queued behind the save
                    var saveService = MetadataHelper.ForBackgroundWork(svc, out var owned);
                    try { TranslationService.Execute(saveService, plan, publish, progress, solution, (item, error) => LogChange(envName, envUrl, item, error, solution)); }
                    finally { owned?.Dispose(); }
                });
            }
            catch (Exception ex)
            {
                _log.Error("Unexpected error: " + MetadataHelper.ErrorText(ex));
            }
            finally
            {
                await Task.Yield();
                foreach (var item in dirty) item.Snapshot = null;
                _saving = false;
                activity.Dispose();
                _visualTimer.Stop();
                _visualsMain = false;
                if (isMain)
                {
                    SyncEntityListLabels();
                    RefreshDetailVisuals();
                }
                UpdatePendingCount();
                var remaining = _pendingCount;
                var msg = failed == 0
                    ? $"[{envName}] Done: {dirty.Count} text(s) saved in {sw.Elapsed.TotalSeconds:0} s."
                    : $"[{envName}] Done with {failed} error(s) – see the log" + (isMain ? "; affected cells are red." : ".");
                if (remaining > 0) msg += $" {remaining} newer change(s) are staged – click Save again.";
                SetStatus(msg);
                if (failed == 0) _log.Success(msg); else _log.Error(msg);
            }
        }

        private void LogChange(string envName, string envUrl, TranslationItem item, string error, string solution)
        {
            foreach (var pair in item.Snapshot ?? new Dictionary<int, string>())
            {
                _changeLog.Add(new ChangeLogEntry
                {
                    Environment = envName,
                    EnvironmentUrl = envUrl,
                    Table = item.Entity,
                    Component = TranslationTransfer.TypeText(item),
                    Where = TranslationTransfer.WhereText(item),
                    Language = Languages.Label(pair.Key),
                    OldValue = item.GetOriginal(pair.Key),
                    NewValue = pair.Value,
                    Result = error == null ? "Saved" : "Error: " + error,
                    Solution = solution
                });
            }
        }

        /// <summary>Updates colours, tooltips, tab titles and the table list in place – no refill, so typing is not interrupted.</summary>
        private void RefreshDetailVisuals()
        {
            // values, colours and tooltips are read from the items when painted
            RepaintGrids();
            foreach (var area in Areas) UpdatePivotTitle(area);
            // one pass over the listed rows (not one row search per loaded table)
            foreach (DataGridViewRow row in _gridEntities.Rows)
                if (row.Tag is EntityListItem item && _details.ContainsKey(item.LogicalName)) RefreshEntityListRow(row);
            UpdateExplain();
        }

        private void SyncEntityListLabels()
        {
            var byName = _entityList.GroupBy(e => e.LogicalName, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            foreach (var details in _details.Values)
            {
                var name = details.EntityItems.FirstOrDefault(i => i.Kind == ItemKind.EntityDisplayName);
                byName.TryGetValue(details.LogicalName, out var listItem);
                if (name == null || listItem == null) continue;
                foreach (var pair in name.Original) listItem.Labels[pair.Key] = pair.Value;
            }
        }

        private void DiscardChanges()
        {
            if (_saving) return;
            foreach (var item in AllDirty().ToList()) item.Revert();
            FillEntityGrid();
            FillDetailGrids();
            UpdatePendingCount();
            SetStatus("Changes discarded.");
        }

        #endregion

        #region Status

        /// <summary>
        /// A running action: status bar + either an overlay over <paramref name="cover"/> (that area waits for it)
        /// or the coloured activity strip under the toolbar.
        /// </summary>
        private Operation BeginOperation(string message, Control cover = null, string detail = null)
        {
            if (IsDisposed) return new Operation(null, null); // tool closed while something was still running
            _operations++;
            SetStatus(message);
            var overlay = cover != null ? BusyOverlay.Cover(cover, message, detail ?? "Please wait …") : null;
            var activity = cover == null ? _activity.Begin(message) : null;
            return new Operation(
                text =>
                {
                    overlay?.Update(text);
                    activity?.Update(message + "  " + text);
                },
                () =>
                {
                    overlay?.Dispose();
                    activity?.Dispose();
                    _operations--;
                    if (_operations == 0 && !_saving) SetStatus("Ready.");
                });
        }

        private void SetStatus(string text) => _lblStatus.Text = text;

        private int _pendingCount;

        private void UpdatePendingCount()
        {
            var count = _pendingCount = AllDirty().Count();
            _btnSave.Text = $"Save ({count})";
            _lblPending.Text = count > 0 ? $"{count} unsaved change(s)" : string.Empty;
            UpdateCommandState();
        }

        private void UpdateCommandState()
        {
            if (_btnSave == null) return;
            var pending = _lblPending.Text.Length > 0;
            _btnLoad.Enabled = !_busy && !_saving;
            _btnReloadEntity.Enabled = !_saving && _selected != null;
            _btnSave.Enabled = !_busy && !_saving && pending;
            _btnDiscard.Enabled = !_saving && pending;
            _ddSolution.Enabled = !_saving && !_busy;
            _txtFilter.Enabled = !_busy;
            _ddCopy.Enabled = !_saving && !_busy;
            _ddTransfer.Enabled = !_busy;
        }

        public override void ClosingPlugin(PluginCloseInfo info)
        {
            if (_saving)
            {
                // never close while writing metadata in the background
                if (!info.Silent) MessageBox.Show(this, "Still saving. Please wait until it has finished.", "Translation Manager", MessageBoxButtons.OK, MessageBoxIcon.Information);
                info.Cancel = true;
                return;
            }
            if (AllDirty().Any() && !info.Silent)
            {
                // one question instead of ours + XrmToolBox's "Are you sure…"
                info.Cancel = MessageBox.Show(this, "Discard unsaved changes and close?", "Translation Manager",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes;
                return;
            }
            base.ClosingPlugin(info);
        }

        #endregion
    }
}
