using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using D365Tools.Shared;
using McTools.Xrm.Connection;
using Microsoft.Xrm.Sdk;
using XrmToolBox.Extensibility;
using XrmToolBox.Extensibility.Interfaces;
using Label = System.Windows.Forms.Label;
using SolutionInfo = D365Tools.Shared.SolutionInfo;

namespace D365Tools.TranslationManager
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
        private readonly Dictionary<ItemArea, DataGridView> _grids = new Dictionary<ItemArea, DataGridView>();
        private readonly Timer _searchTimer = new Timer { Interval = 250 };
        private readonly ToolSettings _settings;

        private List<EntityListItem> _entityList = new List<EntityListItem>();
        private EntityListItem _selected;
        private DataverseEnvironment _env;
        private EnvLanguages _envLanguages;
        private List<int> _languages = new List<int>();
        private bool _busy, _saving, _filling;

        /// <summary>Expanded columns in the Columns tab ("entity.attribute") and the child rows currently shown under them.</summary>
        private readonly HashSet<string> _expanded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<DataGridViewRow> _childRows = new HashSet<DataGridViewRow>();
        private ToolStripDropDownButton _ddExpand;
        private int _operations;

        private ToolStrip _toolbar, _viewbar;
        private ToolStripTextBox _txtFilter;
        private ToolStripButton _btnLoad, _btnReloadEntity, _btnSave, _btnDiscard, _btnOnlyMissing, _btnShowDescriptions, _btnPublish;
        private ToolStripDropDownButton _ddLanguages, _ddTheme, _ddSolution, _ddTransfer, _ddCopy;
        private ToolStripButton _btnChangeLog;

        private List<SolutionInfo> _solutions;
        private SolutionScope _scope;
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
        private ToolStripProgressBar _progress;
        private LogPanel _log;

        public TranslationManagerControl()
        {
            _settings = ToolSettings.Load(typeof(TranslationManagerPlugin));
            UiTheme.SetMode(_settings.Theme);
            BuildUi();
            _searchTimer.Tick += (s, e) =>
            {
                _searchTimer.Stop();
                FillEntityGrid();
                FillDetailGrids();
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
            _btnLoad = UiTheme.Button("Load tables", "Reload the table list (F5)", (s, e) => ExecuteMethod(LoadEntities));
            _txtFilter = new ToolStripTextBox
            {
                AutoSize = false,
                Width = 220,
                ToolTipText = "Optional: logical names, comma separated (e.g. account, contact, salesorder).\nEmpty = all tables with a display name. Enter = Load."
            };
            _txtFilter.KeyDown += (s, e) =>
            {
                if (e.KeyCode != Keys.Enter) return;
                e.SuppressKeyPress = true;
                ExecuteMethod(LoadEntities);
            };
            _btnReloadEntity = UiTheme.Button("Reload table", "Read the labels of the selected table again from Dataverse (discards its unsaved changes)", (s, e) => ReloadCurrentEntity());
            _btnOnlyMissing = UiTheme.Toggle("Only missing", "Only show texts that are empty in one of the selected languages", false, (s, e) => FillDetailGrids());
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
                _btnOnlyMissing,
                _btnShowDescriptions,
                new ToolStripSeparator(),
                _ddExpand,
                _ddLanguages,
                _ddTheme
            });
            UiTheme.StyleToolStrip(_viewbar);
            _viewbar.Padding = new Padding(8, 0, 8, 2);
            RebuildSolutionMenu();
            RebuildCopyMenu();

            // --- Environment info ---
            _lblEnvInfo = UiTheme.Role(new Label
            {
                Dock = DockStyle.Top,
                Height = 30,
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
            var entityPanel = UiHelpers.GridPanel(_gridEntities, "Tables", "Search …", out _lblEntitiesTitle, out _txtEntitySearch);
            _txtEntitySearch.TextChanged += (s, e) => { _searchTimer.Stop(); _searchTimer.Start(); };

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
                foreach (var area in Areas) _grids[area].Visible = area == ActiveArea;
                UpdateExplain();
            };

            var detailHeader = UiHelpers.Header("Select a table on the left", "Search all tabs (name, text) …", out _lblDetailTitle, out _txtDetailSearch);
            _txtDetailSearch.TextChanged += (s, e) => { _searchTimer.Stop(); _searchTimer.Start(); };

            var explainPanel = UiTheme.Role(new Panel { Dock = DockStyle.Fill, Padding = new Padding(12, 8, 12, 6) }, UiRole.Explain);
            _lblExplainTitle = UiTheme.Role(new Label { Dock = DockStyle.Top, Height = 24, Font = UiTheme.Title, AutoEllipsis = true }, UiRole.Explain);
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
            _lblStatus = new ToolStripStatusLabel("Ready.") { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
            _lblPending = new ToolStripStatusLabel { Font = UiTheme.Bold };
            _progress = new ToolStripProgressBar { Width = 220, Visible = false };
            _statusStrip.Items.AddRange(new ToolStripItem[] { _lblStatus, _lblPending, _progress });

            Controls.Add(_outerSplit);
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

        private DataGridView CreateDetailGrid(ItemArea area)
        {
            var grid = new DataGridView
            {
                SelectionMode = DataGridViewSelectionMode.CellSelect,
                MultiSelect = false,
                EditMode = DataGridViewEditMode.EditOnKeystrokeOrF2
            };
            UiTheme.StyleGrid(grid);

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

            if (area == ItemArea.Fields)
            {
                // child rows must stay directly under their column → no sorting here
                foreach (DataGridViewColumn col in grid.Columns) col.SortMode = DataGridViewColumnSortMode.NotSortable;
                grid.CellMouseClick += (s, e) =>
                {
                    if (e.Button == MouseButtons.Left && e.RowIndex >= 0 && e.ColumnIndex >= 0 && grid.Columns[e.ColumnIndex].Name == ExpandColumn)
                        ToggleExpand(grid.Rows[e.RowIndex]);
                };
                grid.KeyDown += (s, e) =>
                {
                    var row = grid.CurrentRow;
                    if (row == null || grid.IsCurrentCellInEditMode) return;
                    var onExpander = grid.CurrentCell?.OwningColumn?.Name == ExpandColumn && (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter);
                    if (onExpander || e.KeyCode == Keys.Add || e.KeyCode == Keys.Subtract)
                    {
                        e.Handled = true;
                        ToggleExpand(row, e.KeyCode == Keys.Add ? true : e.KeyCode == Keys.Subtract ? false : (bool?)null);
                    }
                };
            }

            grid.CellFormatting += DetailGrid_CellFormatting;
            grid.CellBeginEdit += DetailGrid_CellBeginEdit;
            grid.CellValueChanged += DetailGrid_CellValueChanged;
            grid.CurrentCellChanged += (s, e) => { if (grid.Visible) UpdateExplain(); };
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
                grid.Rows.Clear();
                foreach (var col in grid.Columns.Cast<DataGridViewColumn>().Where(c => c.Name.StartsWith(LangColumnPrefix)).ToList())
                    grid.Columns.Remove(col);

                var isList = grid == _gridEntities;
                foreach (var lcid in _languages)
                {
                    var isBase = lcid == _envLanguages?.Base;
                    var col = UiTheme.TextColumn(LangColumnPrefix + lcid, Languages.Name(lcid) + (isBase && !isList ? " (base)" : ""), isList ? 110 : 170, readOnly: isList, fill: true);
                    col.Tag = lcid;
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
            UiHelpers.ConfigureSplit(_outerSplit, 250, 50, _outerSplit.Height - 130);
            UiHelpers.ConfigureSplit(_innerSplit, 220, 300, Math.Max(300, (int)(_innerSplit.Width * 0.30)));
            UiHelpers.ConfigureSplit(_rightSplit, 150, 80, _rightSplit.Height - 170);
            _log.Info("How to: connect → pick a table on the left → type in a language column (double-click/F2) → Save. The box below always explains WHAT and WHERE you are changing.");
            if (Service != null && _env == null) OnConnected(ConnectionDetail);
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == (Keys.Control | Keys.S)) { SaveChanges(); return true; }
            if (keyData == Keys.F5) { ExecuteMethod(LoadEntities); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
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
            _entityList = new List<EntityListItem>();
            _selected = null;
            _envLanguages = null;
            _languages = new List<int>();
            _solutions = null;
            _scope = null;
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
            ExecuteMethod(LoadEntities);

            try
            {
                var solutions = await Task.Run(() => Solutions.Retrieve(svc));
                if (svc != Service) return;
                _solutions = solutions;
            }
            catch (Exception ex)
            {
                _log.Warn("Could not read the solutions: " + MetadataHelper.ErrorText(ex));
                _solutions = new List<SolutionInfo>();
            }
            RebuildSolutionMenu();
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

        /// <summary>Loads the table list (public: XrmToolBox re-invokes it by name after connecting).</summary>
        public async void LoadEntities()
        {
            if (_saving)
            {
                SetStatus("Reloading is possible once the running save has finished – you can keep editing meanwhile.");
                return;
            }
            if (_busy || Service == null) return;
            var names = MetadataHelper.ParseNames(_txtFilter.Text);
            if (names.Count == 0 && _scope != null) names = _scope.EntityNames.ToList();
            var svc = Service;
            _busy = true;
            UpdateCommandState();
            try
            {
                using (BeginOperation(names.Count == 0 ? "Loading table list …" : $"Loading {names.Count} table(s) …"))
                {
                    _entityList = await Task.Run(() => TranslationService.LoadEntityList(svc, names));
                }
                var notFound = names.Where(n => _entityList.All(e => e.LogicalName != n)).ToList();
                if (notFound.Count > 0) _log.Warn("Not found: " + string.Join(", ", notFound));
                _log.Info($"{_entityList.Count} table(s) loaded.");
                FillEntityGrid();
                SetStatus($"{_entityList.Count} table(s) – pick one on the left.");
            }
            catch (Exception ex)
            {
                _log.Error("Loading tables failed: " + MetadataHelper.ErrorText(ex));
                MessageBox.Show(this, MetadataHelper.ErrorText(ex), "Loading failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                _busy = false;
                UpdateCommandState();
            }
        }

        private async Task LoadDetailsAsync(string entity)
        {
            if (_loading.Contains(entity) || Service == null) return;
            _loading.Add(entity);
            UpdateDetailTitle();
            var svc = Service;
            var preferred = _languages.Count > 0 ? _languages[0] : _envLanguages?.Base ?? 1033;
            try
            {
                using (BeginOperation($"Loading labels of {entity} …"))
                {
                    var sw = Stopwatch.StartNew();
                    var details = await Task.Run(() => TranslationService.LoadEntity(svc, entity, preferred));
                    if (svc != Service) return;
                    _details[entity] = details;
                    _log.Info($"{entity}: {details.FieldItems.Count(i => i.Kind == ItemKind.AttributeDisplayName)} columns, {details.OptionItems.Count} choice values, " +
                              $"{details.FormItems.Select(f => f.FormId).Distinct().Count()} forms with {details.FormItems.Count} labels ({sw.Elapsed.TotalSeconds:0.0} s).");
                }
            }
            catch (Exception ex)
            {
                _log.Error($"{entity}: loading failed – {MetadataHelper.ErrorText(ex)}");
            }
            finally
            {
                _loading.Remove(entity);
            }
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
                var rows = _entityList.Where(e => e.Matches(search) && (_scope == null || _scope.ContainsEntity(e.LogicalName)))
                    .Select(CreateEntityRow).ToArray();
                UiHelpers.Refill(_gridEntities, rows);
                _lblEntitiesTitle.Text = _entityList.Count == 0 ? "Tables" : $"Tables ({rows.Length} of {_entityList.Count})";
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

        private void RefreshEntityListRow(string entity)
        {
            var row = _gridEntities.Rows.Cast<DataGridViewRow>().FirstOrDefault(r => (r.Tag as EntityListItem)?.LogicalName == entity);
            if (row == null) return;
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
        }

        private void GridEntities_SelectionChanged(object sender, EventArgs e)
        {
            if (_filling) return;
            var current = _gridEntities.CurrentRow?.Tag as EntityListItem;
            if (current == _selected) return;
            _selected = current;
            ShowDetails();
            UpdateCommandState();
        }

        #endregion

        #region Detail tabs

        private void ShowDetails()
        {
            FillDetailGrids();
            if (_selected != null && CurrentDetails == null) _ = LoadDetailsAsync(_selected.LogicalName);
        }

        private void FillDetailGrids()
        {
            // commit a cell that is being typed in BEFORE refilling, otherwise the input would be lost
            foreach (var grid in _grids.Values.Where(g => g.IsCurrentCellInEditMode)) grid.EndEdit();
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
            _filling = true;
            try
            {
                var all = details?.ItemsFor(area) ?? new List<TranslationItem>();
                var rows = area == ItemArea.Fields && details != null
                    ? ColumnRows(details, grid, search)
                    : all.Where(i => i.Matches(search) && InScope(i))
                        .Where(i => !_btnOnlyMissing.Checked || i.IsMissingAny(_languages) || i.Dirty)
                        .Select(i => CreateDetailRow(grid, i))
                        .ToList();
                UiHelpers.Refill(grid, rows.ToArray());
                UpdatePivotTitle(area);
            }
            finally
            {
                _filling = false;
            }
        }

        /// <summary>Columns tab: one row per column, plus the places it appears when the column is expanded.</summary>
        private List<DataGridViewRow> ColumnRows(EntityTranslations details, DataGridView grid, string search)
        {
            _childRows.Clear();
            var visible = VisibleOccurrences;
            var rows = new List<DataGridViewRow>();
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
                rows.Add(CreateDetailRow(grid, item, null, isColumn ? occurrences.Count : -1, expanded));
                if (!expanded) continue;
                foreach (var occurrence in occurrences)
                {
                    var child = CreateDetailRow(grid, occurrence, item);
                    _childRows.Add(child);
                    rows.Add(child);
                }
            }
            return rows;
        }

        private static string ExpandKey(TranslationItem column) => column.Entity + "." + column.Attribute;

        private HashSet<Occurrence> VisibleOccurrences =>
            new HashSet<Occurrence>(Enum.GetValues(typeof(Occurrence)).Cast<Occurrence>()
                .Where(o => !(_settings.HiddenOccurrences ?? new string[0]).Contains(o.ToString())));

        /// <summary>Expands/collapses the column of a row (a child row toggles its parent).</summary>
        private void ToggleExpand(DataGridViewRow row, bool? expand = null)
        {
            var details = CurrentDetails;
            if (details == null || !(row.Tag is TranslationItem item)) return;
            var column = item.Kind == ItemKind.AttributeDisplayName && !_childRows.Contains(row)
                ? item
                : details.FieldItems.FirstOrDefault(i => i.Kind == ItemKind.AttributeDisplayName && i.Attribute == item.Attribute);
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

        private int TopLevelRows(DataGridView grid) =>
            grid == _grids[ItemArea.Fields] ? grid.Rows.Cast<DataGridViewRow>().Count(r => !_childRows.Contains(r)) : grid.RowCount;

        private void UpdatePivotTitle(ItemArea area)
        {
            var details = CurrentDetails;
            var items = details == null ? new List<TranslationItem>()
                : area == ItemArea.Fields ? details.FieldItems.Concat(details.RelationshipItems).ToList() : details.ItemsFor(area);
            var dirty = items.Any(i => i.Dirty);
            _pivot.SetText((int)area, details == null ? AreaTitle(area) : $"{AreaTitle(area)} ({TopLevelRows(_grids[area])}){(dirty ? " ●" : "")}");
        }

        private DataGridViewRow CreateDetailRow(DataGridView grid, TranslationItem item, TranslationItem parent = null, int occurrences = -1, bool expanded = false)
        {
            var row = new DataGridViewRow { Tag = item };
            row.CreateCells(grid);
            void Set(string column, object value)
            {
                var index = grid.Columns.Contains(column) ? grid.Columns[column].Index : -1;
                if (index >= 0) row.Cells[index].Value = value;
            }

            if (parent == null)
            {
                Set("info1", item.Info1);
                Set("info2", item.Info2);
                Set("info3", item.Info3);
                if (occurrences > 0)
                {
                    Set(ExpandColumn, (expanded ? "▾ " : "▸ ") + occurrences);
                    row.Cells[grid.Columns[ExpandColumn].Index].ToolTipText = expanded
                        ? "Click to collapse (or press −)."
                        : $"{occurrences} more place(s) – click to show and translate them here (or press +).";
                }
            }
            else
            {
                var (where, what, detail) = ChildInfo(item);
                Set("info1", "   ↳ " + where);
                Set("info2", what);
                Set("info3", detail);
            }

            foreach (var lcid in _languages)
            {
                var index = grid.Columns[LangColumnPrefix + lcid].Index;
                row.Cells[index].Value = item.Get(lcid);
                row.Cells[index].ToolTipText = CellTooltip(item, lcid);
            }
            return row;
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

        /// <summary>The same text can be shown in several rows/tabs – keep all of them in sync after an edit.</summary>
        private void SyncItemCells(TranslationItem item)
        {
            var wasFilling = _filling;
            _filling = true;
            try
            {
                foreach (var grid in _grids.Values)
                {
                    foreach (DataGridViewRow row in grid.Rows)
                    {
                        if (!(row.Tag is TranslationItem shown) || (shown != item && shown.LinkedItem != item)) continue;
                        foreach (var lcid in _languages)
                        {
                            var cell = row.Cells[grid.Columns[LangColumnPrefix + lcid].Index];
                            if (cell.IsInEditMode) continue;
                            var value = shown.Get(lcid);
                            if (!Equals(cell.Value, value)) cell.Value = value;
                            cell.ToolTipText = CellTooltip(shown, lcid);
                        }
                        grid.InvalidateRow(row.Index);
                    }
                }
            }
            finally
            {
                _filling = wasFilling;
            }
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
            _lblDetailTitle.Text = CurrentDetails != null ? $"Labels: {name}" : $"Labels: {name} – loading …";
        }

        private void UpdateExplain()
        {
            var grid = ActiveGrid;
            var cell = grid.CurrentCell;
            var item = cell != null && cell.RowIndex >= 0 ? grid.Rows[cell.RowIndex].Tag as TranslationItem : null;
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
            var row = grid.Rows[e.RowIndex];
            if (!(row.Tag is TranslationItem item)) return;
            var column = grid.Columns[e.ColumnIndex];
            var isChild = _childRows.Contains(row);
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
            if (!(grid.Columns[e.ColumnIndex].Tag is int) || !(grid.Rows[e.RowIndex].Tag is TranslationItem item))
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

        private void DetailGrid_CellValueChanged(object sender, DataGridViewCellEventArgs e)
        {
            if (_filling || e.RowIndex < 0) return;
            var grid = (DataGridView)sender;
            if (!(grid.Columns[e.ColumnIndex].Tag is int lcid)) return;
            var row = grid.Rows[e.RowIndex];
            if (!(row.Tag is TranslationItem item)) return;
            var cell = row.Cells[e.ColumnIndex];
            var text = (cell.Value as string ?? string.Empty).Trim();

            if (text.Length == 0 && !item.AllowEmpty && item.GetOriginal(lcid).Length > 0)
            {
                var previous = item.Get(lcid);
                BeginInvoke(new Action(() =>
                {
                    _filling = true;
                    try { cell.Value = previous; }
                    finally { _filling = false; }
                }));
                SetStatus("A name cannot be empty – input reverted.");
                return;
            }

            if (text == item.Get(lcid)) return;
            item.Set(lcid, text);
            item.Error = null;
            cell.ToolTipText = CellTooltip(item, lcid);
            grid.InvalidateRow(e.RowIndex);

            SyncItemCells(item); // same text shown elsewhere (e.g. form label under a column and in the Forms tab)
            foreach (var area in Areas) UpdatePivotTitle(area);
            RefreshEntityListRow(item.Entity);
            UpdatePendingCount();
            UpdateExplain();
        }

        #endregion

        #region Solutions, export/import, copy to other environments

        private void RebuildSolutionMenu()
        {
            Menus.FillSolutionMenu(_ddSolution, _solutions, _scope?.Solution, _addToSolution, SelectSolution, add => _addToSolution = add);
        }

        private async void SelectSolution(SolutionInfo solution)
        {
            if (_saving)
            {
                SetStatus("The solution can be changed once the running save has finished.");
                return;
            }
            if (solution == null)
            {
                _scope = null;
                RebuildSolutionMenu();
                ExecuteMethod(LoadEntities);
                return;
            }
            var svc = Service;
            try
            {
                SolutionScope scope;
                using (BeginOperation($"Reading the components of “{solution.FriendlyName}” …"))
                {
                    scope = await Task.Run(() => Solutions.ResolveScope(svc, solution));
                }
                if (svc != Service) return;
                _scope = scope;
                _log.Info($"Solution “{solution.FriendlyName}”: {scope.Entities.Count} table(s), {scope.Attributes.Count} single column(s)"
                          + (solution.IsManaged ? " – managed: filter only." : _addToSolution ? " – saved changes are added to it." : "."));
                _txtFilter.Text = string.Empty;
                RebuildSolutionMenu();
                LoadEntities();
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
                using (BeginOperation($"Reading labels of {missing.Count} table(s) …"))
                {
                    for (var i = 0; i < missing.Count; i++)
                    {
                        var name = missing[i];
                        SetStatus($"Reading labels {i + 1}/{missing.Count}: {name} …");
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
            if (!await EnsureLoadedAsync(tables)) return;

            var items = tables.Where(_details.ContainsKey).SelectMany(t => _details[t].Translatable).Where(InScope).ToList();
            try
            {
                if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    TranslationTransfer.ExportJson(path, items, _languages, _env?.Name);
                else
                    TranslationTransfer.ExportCsv(path, items, _languages);
                _log.Success($"Exported {items.Count} text(s) of {tables.Count} table(s) in {string.Join(", ", _languages.Select(Languages.Name))} to {path}");
                SetStatus("Export done – translate the file (Excel or an AI tool), then use “Import translations”.");
            }
            catch (Exception ex)
            {
                _log.Error("Export failed: " + MetadataHelper.ErrorText(ex));
            }
        }

        private async void ImportLabels()
        {
            if (Service == null)
            {
                ExecuteMethod(LoadEntities);
                return;
            }
            string path;
            using (var dialog = new OpenFileDialog { Filter = "Translations (*.csv;*.json)|*.csv;*.json|All files (*.*)|*.*" })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                path = dialog.FileName;
            }

            List<ImportRow> rows;
            try
            {
                rows = TranslationTransfer.Read(path);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, MetadataHelper.ErrorText(ex), "Import", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            if (rows.Count == 0)
            {
                MessageBox.Show(this, "The file contains no rows.", "Import", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            var tables = rows.Select(r => string.IsNullOrEmpty(r.Table) ? r.Key.Split('|')[0] : r.Table).Where(t => !string.IsNullOrEmpty(t)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (!await EnsureLoadedAsync(tables)) return;

            var itemsByKey = _details.Values.SelectMany(d => d.Translatable).GroupBy(TranslationTransfer.KeyOf).ToDictionary(g => g.Key, g => g.First());
            var installed = _envLanguages?.All.ToList() ?? _languages;
            var changes = TranslationTransfer.Diff(rows, itemsByKey, installed, out var unknown, out var locked);
            var notes = (unknown > 0 ? $" {unknown} row(s) not found in this environment." : "") + (locked > 0 ? $" {locked} locked text(s) skipped." : "");
            if (changes.Count == 0)
            {
                MessageBox.Show(this, $"No differences – the file matches the current labels.{notes}", "Import", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            var (selected, action) = ShowChangePreview($"Import – {System.IO.Path.GetFileName(path)}",
                $"{changes.Count} text(s) in the file differ from the current labels.{notes} Untick what you do not want. " +
                "Staged texts turn yellow – you can review them table → column → form, then save (or stage and save at once).",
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

        /// <summary>Preview of label changes with check boxes; returns the ticked changes and the clicked action.</summary>
        private (List<LabelChange> selected, string action) ShowChangePreview(string title, string info, List<LabelChange> changes,
            string oldHeader, string newHeader, string[] actions)
        {
            using (var dialog = new GridDialog(title, info, new[] { "Table", "Type", "*Where", "Language", "*" + oldHeader, "*" + newHeader }, true))
            {
                foreach (var change in changes.OrderBy(c => c.Item.Entity).ThenBy(c => (int)c.Item.Area).ThenBy(c => TranslationTransfer.WhereText(c.Item)).ThenBy(c => c.Lcid))
                {
                    dialog.AddRow(change, true, change.Item.Entity, TranslationTransfer.TypeText(change.Item), TranslationTransfer.WhereText(change.Item),
                        Languages.Name(change.Lcid), change.OldValue, change.NewValue);
                }
                for (var i = 0; i < actions.Length; i++) dialog.AddButton(actions[i], true, null, i == 0);
                dialog.AddSelectionButtons();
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

            IOrganizationService targetService = target.ServiceClient ?? target.GetCrmServiceClient(false);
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

            using (BeginOperation($"Comparing {tables.Count} table(s) with {targetEnv.Name} …"))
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
            await RunPlanAsync(targetService, targetEnv.Name, plan, items, _btnPublish.Checked, null, false);
        }

        #endregion

        #region Saving

        private IEnumerable<TranslationItem> AllDirty() => _details.Values.SelectMany(d => d.All).Where(i => i.Dirty);

        private async void SaveChanges()
        {
            if (_saving || _busy || Service == null) return;
            foreach (var g in _grids.Values.Where(g => g.IsCurrentCellInEditMode)) g.EndEdit();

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
            await RunPlanAsync(Service, _env.Name, plan, dirty, publish, solution, true);
        }

        private string SolutionForSave =>
            _scope != null && !_scope.Solution.IsManaged && _addToSolution ? _scope.Solution.UniqueName : null;

        /// <summary>Runs a save plan in the background – for the main environment or a "Copy to" target.</summary>
        private async Task RunPlanAsync(IOrganizationService svc, string envName, List<TranslationService.SaveOperation> plan,
            List<TranslationItem> dirty, bool publish, string solution, bool isMain)
        {
            _saving = true;
            UpdateCommandState();
            if (isMain) RefreshDetailVisuals();
            var total = plan.Count + (publish ? 1 : 0);
            int done = 0, failed = 0;
            _progress.Style = ProgressBarStyle.Blocks;
            _progress.Maximum = Math.Max(1, total);
            _progress.Value = 0;
            _progress.Visible = true;

            var progress = new Progress<SaveProgress>(p =>
            {
                p.Apply?.Invoke(); // model updates always on the UI thread
                if (!p.IsStep)
                {
                    _lblStatus.Text = p.Message;
                    if (p.Success) _log.Info(p.Message); else _log.Error(p.Message);
                    return;
                }
                done++;
                if (!p.Success) failed++;
                _progress.Value = Math.Min(done, _progress.Maximum);
                _lblStatus.Text = $"[{envName}] Saving {done}/{total} – {p.Message}  (you can keep working)";
                if (p.Success) _log.Success($"[{envName}] {p.Message}"); else _log.Error($"[{envName}] {p.Message}");
                UpdatePendingCount();
                if (isMain) RefreshDetailVisuals();
            });

            var sw = Stopwatch.StartNew();
            _log.Info($"[{envName}] Saving {dirty.Count} text(s) with {plan.Count} request(s) in the background – you can keep working.");
            try
            {
                await Task.Run(() =>
                {
                    // own connection: loading other tables meanwhile is not queued behind the save
                    var saveService = MetadataHelper.ForBackgroundWork(svc, out var owned);
                    try { TranslationService.Execute(saveService, plan, publish, progress, solution, (item, error) => LogChange(envName, item, error, solution)); }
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
                _progress.Visible = false;
                if (isMain)
                {
                    SyncEntityListLabels();
                    RefreshDetailVisuals();
                }
                UpdatePendingCount();
                var remaining = AllDirty().Count();
                var msg = failed == 0
                    ? $"[{envName}] Done: {dirty.Count} text(s) saved in {sw.Elapsed.TotalSeconds:0} s."
                    : $"[{envName}] Done with {failed} error(s) – see the log" + (isMain ? "; affected cells are red." : ".");
                if (remaining > 0) msg += $" {remaining} newer change(s) are staged – click Save again.";
                SetStatus(msg);
                if (failed == 0) _log.Success(msg); else _log.Error(msg);
            }
        }

        private void LogChange(string envName, TranslationItem item, string error, string solution)
        {
            foreach (var pair in item.Snapshot ?? new Dictionary<int, string>())
            {
                _changeLog.Add(new ChangeLogEntry
                {
                    Environment = envName,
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
            foreach (var area in Areas)
            {
                var grid = _grids[area];
                foreach (DataGridViewRow row in grid.Rows)
                {
                    if (!(row.Tag is TranslationItem item)) continue;
                    foreach (var lcid in _languages)
                        row.Cells[grid.Columns[LangColumnPrefix + lcid].Index].ToolTipText = CellTooltip(item, lcid);
                }
                grid.Invalidate();
                UpdatePivotTitle(area);
            }
            foreach (var entity in _details.Keys.ToList()) RefreshEntityListRow(entity);
            UpdateExplain();
        }

        private void SyncEntityListLabels()
        {
            foreach (var details in _details.Values)
            {
                var name = details.EntityItems.FirstOrDefault(i => i.Kind == ItemKind.EntityDisplayName);
                var listItem = _entityList.FirstOrDefault(e => e.LogicalName == details.LogicalName);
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

        private IDisposable BeginOperation(string message)
        {
            _operations++;
            SetStatus(message);
            if (!_saving)
            {
                _progress.Style = ProgressBarStyle.Marquee;
                _progress.Visible = true;
            }
            return new ActionDisposable(() =>
            {
                _operations--;
                if (_operations == 0 && !_saving)
                {
                    _progress.Visible = false;
                    _progress.Style = ProgressBarStyle.Blocks;
                    SetStatus("Ready.");
                }
            });
        }

        private void SetStatus(string text) => _lblStatus.Text = text;

        private void UpdatePendingCount()
        {
            var count = AllDirty().Count();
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
            _ddSolution.Enabled = !_saving;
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
