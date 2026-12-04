using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using Itsum.Shared;
using McTools.Xrm.Connection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Metadata.Query;
using Microsoft.Xrm.Sdk.Query;
using XrmToolBox.Extensibility;
using XrmToolBox.Extensibility.Interfaces;
using Label = System.Windows.Forms.Label;
using SolutionInfo = Itsum.Shared.SolutionInfo;

namespace Itsum.AuditManager
{
    /// <summary>
    /// Shows auditing of tables and columns for several environments (e.g. DEV/TEST/PROD) side by side.
    /// Changes are staged and saved in the background – environments in parallel.
    /// </summary>
    public class AuditManagerControl : MultipleConnectionsPluginControlBase, IGitHubPlugin, IHelpPlugin
    {
        private const int EagerAttributeLoadLimit = 30;
        private const string EnvColumnPrefix = "env_";
        private const string LabelColumnPrefix = "lbl_";

        private static readonly string[] EntityProperties =
            { "LogicalName", "DisplayName", "IsAuditEnabled", "IsCustomEntity", "MetadataId" };

        private static readonly string[] AttributeProperties =
            { "LogicalName", "DisplayName", "IsAuditEnabled", "AttributeType", "AttributeTypeName", "AttributeOf", "IsCustomAttribute", "MetadataId" };

        private readonly List<DataverseEnvironment> _envs = new List<DataverseEnvironment>();
        private readonly Dictionary<string, AuditEntityRow> _entities = new Dictionary<string, AuditEntityRow>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<DataverseEnvironment, OrgAuditInfo> _orgAudit = new Dictionary<DataverseEnvironment, OrgAuditInfo>();
        private readonly Timer _searchTimer = new Timer { Interval = 250 };
        private bool _searchEntities, _searchFields;
        /// <summary>Save progress: pending count + repaint at most every 200 ms (not once per request).</summary>
        private readonly Timer _visualTimer = new Timer { Interval = 200 };
        private readonly ToolTip _toolTip = new ToolTip();
        private readonly ToolSettings _settings;

        private List<int> _languages = new List<int>();
        private EnvLanguages _languageInfo;
        private AuditEntityRow _selectedEntity;
        private bool _busy;
        private bool _saving;
        private bool _filling;
        private int _operations;

        private ToolStrip _toolbar, _viewbar;
        private ToolStripTextBox _txtFilter;
        private ToolStripButton _btnLoad, _btnSave, _btnDiscard, _btnOnlyDiff, _btnHideLocked, _btnPublish, _btnChangeLog;
        private ToolStripDropDownButton _ddAlign, _ddLanguages, _ddTheme, _ddSolution, _ddAuditData;

        private List<SolutionInfo> _solutions;
        private SolutionScope _scope;
        private readonly Dictionary<Guid, SolutionScope> _scopeCache = new Dictionary<Guid, SolutionScope>();
        private bool _addToSolution = true;
        /// <summary>All tables were read (switching to a solution then needs no request).</summary>
        private bool _allTablesLoaded;
        private ActivityBar _activity;
        private readonly ChangeLog _changeLog = new ChangeLog();
        private FlowLayoutPanel _envBar;
        private DataGridView _gridEntities, _gridFields;
        private TextBox _txtEntitySearch, _txtFieldSearch;
        private Label _lblEntitiesTitle, _lblFieldsTitle;
        private SplitContainer _outerSplit, _innerSplit;
        private StatusStrip _statusStrip;
        private ToolStripStatusLabel _lblStatus, _lblPending;
        private LogPanel _log;

        public AuditManagerControl()
        {
            _settings = ToolSettings.Load(typeof(AuditManagerPlugin));
            UiTheme.SetMode(_settings.Theme);
            BuildUi();
            _searchTimer.Tick += (s, e) =>
            {
                _searchTimer.Stop();
                // only the grid whose search box changed
                if (_searchEntities) FillEntityGrid();
                if (_searchFields) FillFieldGrid();
                _searchEntities = _searchFields = false;
            };
            _visualTimer.Tick += (s, e) =>
            {
                _visualTimer.Stop();
                UpdatePendingCount();
                _gridEntities.Invalidate();
                _gridFields.Invalidate();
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
                _toolTip.Dispose();
            }
            base.Dispose(disposing);
        }

        #region UI

        private void BuildUi()
        {
            SuspendLayout();
            Font = UiTheme.Regular;

            // --- Toolbar ---
            _toolbar = new ToolStrip();
            _btnLoad = UiTheme.Button("Load", "Load tables and audit settings from all connected environments (F5)", (s, e) => ExecuteMethod(LoadEntities));
            _txtFilter = new ToolStripTextBox
            {
                AutoSize = false,
                Width = 260,
                Text = "account, contact, salesorder",
                ToolTipText = "Logical names, comma separated (e.g. account, contact, salesorder).\nLeave empty for all tables (or the tables of the chosen solution). Enter = Load."
            };
            _txtFilter.KeyDown += (s, e) =>
            {
                if (e.KeyCode != Keys.Enter) return;
                e.SuppressKeyPress = true;
                ExecuteMethod(LoadEntities);
            };

            _btnOnlyDiff = UiTheme.Toggle("Only differences", "Only show tables/columns whose auditing differs between environments", false, (s, e) => RefreshGrids());
            _btnHideLocked = UiTheme.Toggle("Hide locked", "Hide tables/columns whose audit setting cannot be changed (IsAuditEnabled.CanBeChanged = false)", true, (s, e) => RefreshGrids());
            _ddAlign = new ToolStripDropDownButton("Align")
            {
                ToolTipText = "Copy the audit settings of the selected tables (including all columns) from one environment to others.\nOnly staged – nothing is written until you click Save."
            };
            _ddLanguages = new ToolStripDropDownButton("Languages") { ToolTipText = "Which languages to show display names in (saved per tool)" };
            Menus.KeepOpenOnCheck(_ddLanguages);
            _ddTheme = Menus.ThemeMenu(ChangeTheme);

            _btnSave = UiTheme.PrimaryButton("Save (0)", "Save all staged changes in the background (Ctrl+S)", (s, e) => SaveChanges());
            _btnDiscard = UiTheme.Button("Discard", "Undo all unsaved changes", (s, e) => DiscardChanges());
            _btnPublish = UiTheme.Toggle("Publish after save", "After saving, publish only the changed tables (recommended – auditing takes effect after publishing)", true, null);
            _btnSave.Alignment = ToolStripItemAlignment.Right;
            _btnDiscard.Alignment = ToolStripItemAlignment.Right;
            _btnPublish.Alignment = ToolStripItemAlignment.Right;

            _ddSolution = new ToolStripDropDownButton("Solution: all")
            {
                ToolTipText = "Only show the tables/columns of one solution (read from the main environment) –\nand optionally add saved audit changes to it (unmanaged, main environment only)."
            };
            _ddAuditData = new ToolStripDropDownButton("Audit data")
            {
                ToolTipText = "Per environment: organization audit settings (on/off, user access, retention), audit log size per table, audit history of a record."
            };
            _btnChangeLog = UiTheme.Button("Change log (0)", "Export everything saved in this session (old → new) as CSV", (s, e) => _changeLog.Export(this, "AuditManager"));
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
                new ToolStripSeparator(),
                _ddAlign,
                _ddAuditData,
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
                _btnOnlyDiff,
                _btnHideLocked,
                new ToolStripSeparator(),
                _ddLanguages,
                _ddTheme,
                ColorLegend.Create(
                    ("Audit on", () => UiTheme.OnBack, null, "Green: auditing is enabled."),
                    ("≠ differs", () => UiTheme.WarnBack, () => UiTheme.WarnText, "Orange ≠: the environments differ (or the item is missing in one)."),
                    ("Changed – not saved", () => UiTheme.PendingBack, null, "Yellow: you ticked/unticked it – it is written with “Save”."),
                    ("Saving …", () => UiTheme.SavingBack, null, "Blue: being written right now (in the background)."),
                    ("Error", () => UiTheme.ErrorBack, null, "Red: saving failed – see the log."),
                    ("Not there", () => UiTheme.MissingBack, () => UiTheme.TextDisabled, "Grey –: the table/column does not exist in this environment."))
            });
            UiTheme.StyleToolStrip(_viewbar);
            _viewbar.Padding = new Padding(8, 0, 8, 2);
            RebuildSolutionMenu();
            RebuildAuditDataMenu();

            // --- Environment bar ---
            _envBar = UiTheme.Role(new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                Height = 46,
                Padding = new Padding(8, 7, 8, 5),
                WrapContents = false,
                AutoScroll = true
            }, UiRole.Alt);

            // --- Grids ---
            _gridEntities = CreateGrid();
            _gridFields = CreateGrid();
            _gridEntities.SelectionChanged += GridEntities_SelectionChanged;

            var entityPanel = UiHelpers.GridPanel(_gridEntities, "Tables", "Search (name or display name) …  Ctrl+F", out _lblEntitiesTitle, out _txtEntitySearch);
            var fieldPanel = UiHelpers.GridPanel(_gridFields, "Columns", "Search columns …  Ctrl+F", out _lblFieldsTitle, out _txtFieldSearch);
            _txtEntitySearch.TextChanged += (s, e) => { _searchEntities = true; _searchTimer.Stop(); _searchTimer.Start(); };
            _txtFieldSearch.TextChanged += (s, e) => { _searchFields = true; _searchTimer.Stop(); _searchTimer.Start(); };

            _innerSplit = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Vertical, SplitterWidth = 5 };
            _innerSplit.Panel1.Controls.Add(entityPanel);
            _innerSplit.Panel2.Controls.Add(fieldPanel);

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

            // what runs in the background (saving) – under the environment bar
            _activity = new ActivityBar();

            // Docking order: Fill first, then Top/Bottom
            Controls.Add(_outerSplit);
            Controls.Add(_activity);
            Controls.Add(_envBar);
            Controls.Add(_viewbar);
            Controls.Add(_toolbar);
            Controls.Add(_statusStrip);

            RebuildColumns(_gridEntities, false);
            RebuildColumns(_gridFields, true);
            RebuildAlignMenu();
            RebuildLanguageMenu();
            RenderEnvBar();
            UpdateCommandState();
            ResumeLayout();
        }

        /// <summary>Tables + columns (everything except the log) – covered while loading.</summary>
        private Control ContentArea => _outerSplit.Panel1;

        /// <summary>Column side – covered while columns are read.</summary>
        private Control ColumnArea => _innerSplit.Panel2;

        private DataGridView CreateGrid()
        {
            var grid = new DataGridView
            {
                SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                MultiSelect = true,
                EditMode = DataGridViewEditMode.EditOnKeystrokeOrF2
            };
            UiTheme.StyleGrid(grid);
            grid.CellFormatting += Grid_CellFormatting;
            grid.CellBeginEdit += Grid_CellBeginEdit;
            grid.CellValueChanged += Grid_CellValueChanged;
            grid.CurrentCellDirtyStateChanged += (s, e) =>
            {
                if (grid.IsCurrentCellDirty && grid.CurrentCell is DataGridViewCheckBoxCell)
                    grid.CommitEdit(DataGridViewDataErrorContexts.Commit);
            };
            grid.ColumnHeaderMouseClick += Grid_ColumnHeaderMouseClick;
            grid.KeyDown += (s, e) =>
            {
                // Space toggles all selected rows in the current environment column
                if (e.KeyCode == Keys.Space && grid.CurrentCell != null && grid.Columns[grid.CurrentCell.ColumnIndex].Tag is DataverseEnvironment env && grid.SelectedRows.Count > 1)
                {
                    e.Handled = true;
                    ToggleSelected(grid, env);
                }
            };
            return grid;
        }

        private void RebuildColumns(DataGridView grid, bool fields)
        {
            grid.Rows.Clear();
            grid.Columns.Clear();

            var diff = UiTheme.TextColumn("diff", "≠", 30);
            diff.ToolTipText = "≠ = auditing differs between environments (or the item is missing in one of them).";
            diff.HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleCenter;
            grid.Columns.Add(diff);
            grid.Columns.Add(UiTheme.TextColumn("logical", "Logical name", 165));

            // Environment columns right after the name so they never scroll out of view
            for (var i = 0; i < _envs.Count; i++)
            {
                var env = _envs[i];
                var col = UiTheme.CheckColumn(EnvColumnPrefix + i, env.Name, 82);
                col.Tag = env;
                col.ToolTipText = $"{env.Name}\n{env.Url}\n\nTicked = auditing enabled.\nRight-click this header: enable/disable all visible rows.";
                col.HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleCenter;
                if (env.Color.HasValue)
                {
                    col.HeaderCell.Style.BackColor = env.Color.Value;
                    col.HeaderCell.Style.SelectionBackColor = env.Color.Value;
                    col.HeaderCell.Style.ForeColor = env.Detail.EnvironmentTextColor ?? Color.White;
                }
                grid.Columns.Add(col);
            }

            foreach (var lcid in _languages)
            {
                var col = UiTheme.TextColumn(LabelColumnPrefix + lcid, Languages.Name(lcid), 120, fill: true);
                col.ToolTipText = $"Display name – {Languages.Label(lcid)}" + (lcid == _languageInfo?.Base ? " (base language)" : "");
                col.Tag = lcid;
                grid.Columns.Add(col);
            }
            if (fields) grid.Columns.Add(UiTheme.TextColumn("type", "Type", 100));
            grid.Columns.Add(UiTheme.TextColumn("origin", "Origin", 70));
        }

        private void RebuildAlignMenu()
        {
            _ddAlign.DropDownItems.Clear();
            if (_envs.Count < 2)
            {
                _ddAlign.DropDownItems.Add(new ToolStripMenuItem("Connect at least 2 environments first") { Enabled = false });
            }
            else
            {
                foreach (var source in _envs)
                {
                    var sourceItem = new ToolStripMenuItem($"Copy from {source.Name}");
                    foreach (var target in _envs.Where(t => t != source))
                    {
                        sourceItem.DropDownItems.Add($"→ to {target.Name}", null, (s, e) => AlignSelected(source, new[] { target }));
                    }
                    if (_envs.Count > 2)
                    {
                        var others = _envs.Where(t => t != source).ToList();
                        sourceItem.DropDownItems.Add($"→ to all others ({string.Join(", ", others)})", null, (s, e) => AlignSelected(source, others));
                    }
                    _ddAlign.DropDownItems.Add(sourceItem);
                }
            }
            UiTheme.ApplyMenu(_ddAlign);
        }

        private void RebuildLanguageMenu()
        {
            Menus.FillLanguageMenu(_ddLanguages, _languageInfo, _languages, ChangeLanguages);
        }

        private void ChangeLanguages(List<int> selection)
        {
            var isDefault = _languageInfo != null && selection.SequenceEqual(_languageInfo.Defaults);
            _languages = selection;
            _settings.Languages = isDefault ? new int[0] : selection.ToArray();
            _settings.Save(typeof(AuditManagerPlugin));
            RebuildColumns(_gridEntities, false);
            RebuildColumns(_gridFields, true);
            RebuildLanguageMenu();
            ApplyTheme();
            RefreshGrids();
        }

        private void ChangeTheme(ThemeMode mode)
        {
            _settings.Theme = mode;
            _settings.Save(typeof(AuditManagerPlugin));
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
            RenderEnvBar();
        }

        private void RenderEnvBar()
        {
            _envBar.SuspendLayout();
            foreach (Control c in _envBar.Controls.Cast<Control>().ToList()) c.Dispose();
            _envBar.Controls.Clear();
            _envBar.BackColor = UiTheme.SurfaceAlt;

            foreach (var env in _envs) _envBar.Controls.Add(CreateEnvChip(env));

            var add = new Button
            {
                Text = "+ Add environment",
                AutoSize = true,
                FlatStyle = FlatStyle.Flat,
                BackColor = UiTheme.Surface,
                ForeColor = UiTheme.Accent,
                Font = UiTheme.Bold,
                Margin = new Padding(0, 0, 8, 0),
                Height = 26,
                Cursor = Cursors.Hand
            };
            add.FlatAppearance.BorderColor = UiTheme.Accent;
            add.Click += (s, e) => ExecuteMethod(AddEnvironment);
            _toolTip.SetToolTip(add, "Add another connection (e.g. TEST or PROD) from the XrmToolBox connection manager.");
            _envBar.Controls.Add(add);

            if (_envs.Count < 3)
            {
                _envBar.Controls.Add(new Label
                {
                    AutoSize = true,
                    ForeColor = UiTheme.TextSecondary,
                    Margin = new Padding(0, 5, 0, 0),
                    Text = _envs.Count == 0
                        ? "Connect to your first environment (e.g. DEV), then add TEST and PROD."
                        : "Tip: add TEST and PROD with “+ Add environment” – each becomes its own column."
                });
            }
            _envBar.ResumeLayout();
        }

        private Control CreateEnvChip(DataverseEnvironment env)
        {
            var chip = new FlowLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                WrapContents = false,
                BackColor = UiTheme.Surface,
                BorderStyle = BorderStyle.FixedSingle,
                Padding = new Padding(4, 2, 4, 0),
                Margin = new Padding(0, 0, 8, 0)
            };
            Label ChipLabel(string text, Color color, Font font = null) =>
                new Label { Text = text, AutoSize = true, ForeColor = color, Font = font ?? UiTheme.Regular, Margin = new Padding(0, 3, 4, 0) };

            chip.Controls.Add(ChipLabel("●", env.Color ?? UiTheme.Accent));
            var name = ChipLabel(env.Name, UiTheme.TextPrimary, UiTheme.Bold);
            _toolTip.SetToolTip(name, env.Url + (env.IsPrimary ? "\n(main XrmToolBox connection)" : ""));
            chip.Controls.Add(name);

            if (_orgAudit.TryGetValue(env, out var org))
            {
                if (org.Error != null)
                {
                    var l = ChipLabel("Org audit: ?", UiTheme.TextSecondary);
                    _toolTip.SetToolTip(l, org.Error);
                    chip.Controls.Add(l);
                }
                else if (org.IsAuditEnabled)
                {
                    var l = ChipLabel("Org audit: on", UiTheme.OnText);
                    _toolTip.SetToolTip(l, "Organization-wide auditing is enabled." + (org.IsUserAccessAuditEnabled ? "\nUser access is logged as well." : "")
                                           + (org.RetentionDays.HasValue ? $"\nRetention: {Days(org.RetentionDays)}" : "")
                                           + "\nChange: Audit data → " + env.Name + " → Organization audit settings.");
                    chip.Controls.Add(l);
                }
                else
                {
                    var l = ChipLabel("Org audit: OFF", UiTheme.ErrorText, UiTheme.Bold);
                    _toolTip.SetToolTip(l, "Organization-wide auditing is off. Table/column settings are saved but only take effect once it is enabled.");
                    chip.Controls.Add(l);
                    var link = new LinkLabel { Text = "enable", AutoSize = true, Margin = new Padding(0, 3, 4, 0), LinkColor = UiTheme.Accent, ActiveLinkColor = UiTheme.Accent };
                    link.LinkClicked += (s, e) => EnableOrgAudit(env);
                    chip.Controls.Add(link);
                }
            }

            var auditData = new LinkLabel { Text = "Audit data ▾", AutoSize = true, Margin = new Padding(0, 3, 4, 0), LinkColor = UiTheme.Accent, ActiveLinkColor = UiTheme.Accent, LinkBehavior = LinkBehavior.HoverUnderline };
            _toolTip.SetToolTip(auditData, $"{env.Name}: organization audit settings, audit log size per table, audit history of a record");
            auditData.LinkClicked += (s, e) => ShowAuditDataMenu(env, auditData);
            chip.Controls.Add(auditData);

            if (!env.IsPrimary)
            {
                var remove = new LinkLabel { Text = "✕", AutoSize = true, Margin = new Padding(2, 3, 0, 0), LinkColor = UiTheme.TextSecondary, ActiveLinkColor = UiTheme.TextSecondary, LinkBehavior = LinkBehavior.NeverUnderline };
                _toolTip.SetToolTip(remove, $"Remove {env.Name} from the comparison");
                remove.LinkClicked += (s, e) =>
                {
                    if (_saving) return;
                    RemoveAdditionalOrganization(env.Detail);
                };
                chip.Controls.Add(remove);
            }
            return chip;
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            UiHelpers.ConfigureSplit(_outerSplit, 200, 60, _outerSplit.Height - 150);
            UiHelpers.ConfigureSplit(_innerSplit, 250, 250, (int)(_innerSplit.Width * 0.45));
            if (Service != null) RebuildEnvironments();
            _log.Info("How to: 1) connect to DEV  2) “+ Add environment” for TEST/PROD  3) enter tables (empty = all) → Load  4) tick → Save.");
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == (Keys.Control | Keys.S)) { SaveChanges(); return true; }
            if (keyData == Keys.F5) { ExecuteMethod(LoadEntities); return true; }
            if (keyData == (Keys.Control | Keys.F)) { FocusSearch(); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        /// <summary>Ctrl+F: the search box of the list you are in (columns on the right, otherwise tables); again = the other one.</summary>
        internal void FocusSearch()
        {
            var box = _txtEntitySearch.Focused ? _txtFieldSearch
                : _txtFieldSearch.Focused ? _txtEntitySearch
                : _innerSplit.Panel2.ContainsFocus ? _txtFieldSearch
                : _txtEntitySearch;
            box.Focus();
            box.SelectAll();
        }

        #endregion

        #region Connections

        public override void UpdateConnection(IOrganizationService newService, ConnectionDetail detail, string actionName, object parameter)
        {
            base.UpdateConnection(newService, detail, actionName, parameter);
            if (actionName != "AdditionalOrganization") RebuildEnvironments();
        }

        protected override void ConnectionDetailsUpdated(NotifyCollectionChangedEventArgs e)
        {
            RebuildEnvironments();
        }

        /// <summary>Called by "+ Add environment" (public: XrmToolBox re-invokes it by name after connecting).</summary>
        public void AddEnvironment()
        {
            if (_saving)
            {
                SetStatus("Environments can be added once the running save has finished.");
                return;
            }
            AddAdditionalOrganization();
        }

        /// <summary>Additional environments whose connection is being opened (in the background).</summary>
        private readonly HashSet<ConnectionDetail> _connecting = new HashSet<ConnectionDetail>();

        /// <summary>Opened connections of the additional environments.</summary>
        private readonly Dictionary<ConnectionDetail, IOrganizationService> _additionalServices = new Dictionary<ConnectionDetail, IOrganizationService>();

        private List<ConnectionDetail> AdditionalDetails() =>
            AdditionalConnectionDetails.ToList()
                .Where(d => ConnectionDetail == null || d.ConnectionId != ConnectionDetail.ConnectionId)
                .ToList();

        /// <summary>
        /// Updates the environment columns. Additional environments that are not connected yet are connected in the
        /// background first (signing in can take many seconds) – XrmToolBox stays responsive meanwhile.
        /// </summary>
        private async void RebuildEnvironments()
        {
            if (InvokeRequired) { BeginInvoke(new Action(RebuildEnvironments)); return; }
            if (IsDisposed) return;

            var pending = AdditionalDetails()
                // not d.ServiceClient: reading it connects synchronously (XrmToolBox froze while signing in)
                .Where(d => !_additionalServices.ContainsKey(d) && !_connecting.Contains(d))
                .ToList();
            if (pending.Count > 0)
            {
                // what is connected already is shown at once
                ApplyEnvironments();
                foreach (var detail in pending) _connecting.Add(detail);
                var names = string.Join(", ", pending.Select(d => d.ConnectionName));
                using (BeginOperation($"Connecting to {names} …", null, "Signing in to the added environment(s) – you can keep working."))
                {
                    await Task.WhenAll(pending.Select(async detail =>
                    {
                        try
                        {
                            var svc = await DataverseConnections.ConnectAsync(detail);
                            if (svc != null) _additionalServices[detail] = svc;
                            else _log.Error($"No connection to {detail.ConnectionName}.");
                        }
                        catch (Exception ex)
                        {
                            _log.Error($"No connection to {detail.ConnectionName}: {MetadataHelper.ErrorText(ex)}");
                        }
                        finally
                        {
                            _connecting.Remove(detail);
                        }
                    }));
                }
                if (IsDisposed) return;
            }
            ApplyEnvironments();
        }

        /// <summary>Shows the main environment plus every additional environment whose connection is open.</summary>
        private void ApplyEnvironments()
        {
            var envs = new List<DataverseEnvironment>();
            if (Service != null && ConnectionDetail != null)
                envs.Add(new DataverseEnvironment(ConnectionDetail, Service, true));
            var additional = AdditionalDetails();
            foreach (var removed in _additionalServices.Keys.Where(k => !additional.Contains(k)).ToList())
                _additionalServices.Remove(removed); // removed in XrmToolBox
            foreach (var detail in additional)
            {
                if (_additionalServices.TryGetValue(detail, out var svc) && svc != null)
                    envs.Add(new DataverseEnvironment(detail, svc, false));
            }

            var unchanged = envs.Count == _envs.Count
                && envs.Zip(_envs, (a, b) => ReferenceEquals(a.Detail, b.Detail) && ReferenceEquals(a.Service, b.Service)).All(x => x);
            if (unchanged) return;

            var oldPrimary = _envs.FirstOrDefault(e => e.IsPrimary);
            var newPrimary = envs.FirstOrDefault(e => e.IsPrimary);
            var primaryChanged = oldPrimary == null || newPrimary == null
                                 || !Equals(oldPrimary.Detail.ConnectionId, newPrimary.Detail.ConnectionId)
                                 || !ReferenceEquals(oldPrimary.Service, newPrimary.Service);
            // environment added/removed: the same tables again (the new environment needs its column);
            // another main environment: the tables of the filter again (like before); nothing loaded yet: wait for Load
            var reload = _entities.Count == 0 ? null
                : !primaryChanged ? (_allTablesLoaded ? new List<string>() : _entities.Keys.ToList())
                : MetadataHelper.ParseNames(_txtFilter.Text);
            if (CollectChanges().Count > 0) _log.Warn("Environments changed – unsaved changes were discarded.");

            _envs.Clear();
            _envs.AddRange(envs);
            _entities.Clear();
            _allTablesLoaded = false;
            _orgAudit.Clear();
            _selectedEntity = null;

            RebuildColumns(_gridEntities, false);
            RebuildColumns(_gridFields, true);
            RebuildAlignMenu();
            RebuildAuditDataMenu();
            if (primaryChanged)
            {
                // solutions are read from the main environment
                _solutions = null;
                _scope = null;
                _scopeCache.Clear();
                // nothing loaded yet: suggest the tables used last time in this environment
                var remembered = reload == null ? _settings.ChoiceFor(PrimaryUrl)?.Tables : null;
                if (remembered != null) _txtFilter.Text = remembered;
                RebuildSolutionMenu();
                LoadSolutions();
            }
            ApplyTheme();
            UpdateFieldsTitle();
            _lblEntitiesTitle.Text = "Tables";
            UpdatePendingCount();

            if (_envs.Count > 0) _log.Info($"Connected: {string.Join(", ", _envs.Select(x => x.Name))}");
            SetStatus(_envs.Count == 0 ? "Not connected." : reload != null ? "Reading the tables for the changed environments …" : ConnectedHint());
            if (reload != null && _envs.Count > 0) _ = LoadTablesAsync(reload, true);
        }

        private async void EnableOrgAudit(DataverseEnvironment env)
        {
            if (!_orgAudit.TryGetValue(env, out var org) || org.OrganizationId == Guid.Empty) return;
            if (MessageBox.Show(this,
                    $"Enable organization-wide auditing in “{env.Name}”?\n\n(Same as Settings → Auditing → “Start Auditing”.)",
                    "Organization auditing", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            try
            {
                using (BeginOperation($"Enabling organization auditing in {env.Name} …", ContentArea, "Same as Settings → Auditing → Start Auditing."))
                {
                    await Task.Run(() => env.Service.Update(new Entity("organization", org.OrganizationId) { ["isauditenabled"] = true }));
                }
                org.IsAuditEnabled = true;
                _log.Success($"[{env.Name}] Organization-wide auditing enabled.");
                RenderEnvBar();
            }
            catch (Exception ex)
            {
                _log.Error($"[{env.Name}] Could not enable organization auditing: {MetadataHelper.ErrorText(ex)}");
            }
        }

        #endregion

        #region Loading

        private sealed class EnvLoadResult
        {
            public DataverseEnvironment Env;
            public EntityMetadata[] Entities = new EntityMetadata[0];
            public OrgAuditInfo Org;
            public Exception Error;
        }

        /// <summary>Loads tables from all environments (public: XrmToolBox re-invokes it by name after connecting).</summary>
        public async void LoadEntities()
        {
            if (_saving)
            {
                SetStatus("Reloading is possible once the running save has finished – you can keep editing meanwhile.");
                return;
            }
            if (_busy) return;
            if (_envs.Count == 0) RebuildEnvironments();
            if (_envs.Count == 0) return;
            if (CollectChanges().Count > 0 && MessageBox.Show(this, "There are unsaved changes. Reload and discard them?",
                    "Reload", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;

            var names = MetadataHelper.ParseNames(_txtFilter.Text);
            if (names.Count == 0 && _scope != null) names = _scope.EntityNames.ToList();
            if (_scope == null) Remember((s, url) => s.RememberTables(url, _txtFilter.Text.Trim()));
            await LoadTablesAsync(names, true);
        }

        /// <summary>
        /// Reads tables (empty = all) from all environments. <paramref name="refresh"/> = read everything again
        /// (Load / F5); otherwise tables read before stay (with their staged changes) and only missing ones are read.
        /// </summary>
        private async Task LoadTablesAsync(List<string> names, bool refresh)
        {
            if (_busy || _saving || _envs.Count == 0) return;
            var all = names.Count == 0;
            var missing = all || refresh ? names : names.Where(n => !_entities.ContainsKey(n)).ToList();
            var read = refresh || (all ? !_allTablesLoaded : missing.Count > 0);
            var envs = _envs.ToList();
            var watch = Stopwatch.StartNew();

            if (read)
            {
                _busy = true;
                UpdateCommandState();
                try
                {
                    EnvLoadResult[] results;
                    // languages and organization settings only on a full load (or when still unknown)
                    var full = refresh || envs.Any(e => !_orgAudit.ContainsKey(e));
                    using (BeginOperation(all ? "Loading all tables …" : $"Loading {missing.Count} table(s) from {envs.Count} environment(s) …", ContentArea,
                               (all ? "Every table with its audit setting" : string.Join(", ", missing.Take(6)) + (missing.Count > 6 ? $" and {missing.Count - 6} more" : ""))
                               + $" – from {string.Join(", ", envs.Select(e => e.Name))}."))
                    {
                        results = await Task.WhenAll(envs.Select(env => Task.Run(() => LoadEnvironment(env, missing, full))));
                    }

                    if (refresh)
                    {
                        _entities.Clear();
                        _orgAudit.Clear();
                        _selectedEntity = null;
                        _allTablesLoaded = false;
                    }

                    foreach (var r in results)
                    {
                        if (r.Org != null) _orgAudit[r.Env] = r.Org;
                        if (r.Error != null)
                        {
                            _log.Error($"[{r.Env.Name}] Loading failed: {MetadataHelper.ErrorText(r.Error)}");
                            continue;
                        }
                        foreach (var em in r.Entities)
                        {
                            if (!_entities.TryGetValue(em.LogicalName, out var row))
                            {
                                row = new AuditEntityRow { LogicalName = em.LogicalName, IsCustom = em.IsCustomEntity == true };
                                _entities[em.LogicalName] = row;
                            }
                            else if (row.Flags.TryGetValue(r.Env, out var existing) && existing.Current != existing.Original)
                            {
                                continue; // read before and changed meanwhile – keep the staged change
                            }
                            MetadataHelper.MergeLabels(row.Labels, em.DisplayName);
                            var value = em.IsAuditEnabled?.Value ?? false;
                            row.Flags[r.Env] = new AuditFlag
                            {
                                Exists = true,
                                CanChange = em.IsAuditEnabled?.CanBeChanged ?? false,
                                Original = value,
                                Current = value,
                                MetadataId = em.MetadataId ?? Guid.Empty
                            };
                        }
                        var org = _orgAudit.TryGetValue(r.Env, out var o) ? o : null;
                        _log.Info($"[{r.Env.Name}] {r.Entities.Length} table(s) read in {watch.Elapsed.TotalSeconds:0.0} s. Organization auditing: {(org == null || org.Error != null ? "unknown" : org.IsAuditEnabled ? "on" : "OFF")}");
                    }
                    if (all && results.All(r => r.Error == null)) _allTablesLoaded = true;
                }
                catch (Exception ex)
                {
                    _log.Error("Loading failed: " + MetadataHelper.ErrorText(ex));
                    MessageBox.Show(this, MetadataHelper.ErrorText(ex), "Loading failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }
                finally
                {
                    _busy = false;
                    UpdateCommandState();
                }
            }

            var notFound = names.Where(n => !_entities.ContainsKey(n)).ToList();
            if (notFound.Count > 0) _log.Warn($"Not found in any environment: {string.Join(", ", notFound)}");

            UpdateLanguages();
            RenderEnvBar();
            FillEntityGrid();
            var shown = FilteredEntities().Count();
            if (!read) _log.Info($"{shown} table(s) shown from memory – nothing to read (Load / F5 reads them again).");
            SetStatus(_entities.Count > 0 ? $"{shown} table(s) shown."
                : notFound.Count > 0 ? "Not found: " + string.Join(", ", notFound) : "No tables found.");

            // columns right away for a handful of tables, otherwise when a table is selected
            var wanted = (all ? _entities.Values : names.Where(_entities.ContainsKey).Select(n => _entities[n])).ToList();
            if (wanted.Count <= EagerAttributeLoadLimit)
                await LoadAttributesAsync(wanted);
            else
                ShowFields();
        }


        /// <summary>Languages of the main environment first, then the ones only installed in the others.</summary>
        private void UpdateLanguages()
        {
            var withLanguages = _envs.Where(e => e.Languages != null && e.Languages.Base > 0).ToList();
            if (withLanguages.Count == 0) return;
            var primary = withLanguages[0].Languages;
            var info = new EnvLanguages
            {
                Base = primary.Base,
                Provisioned = withLanguages.SelectMany(e => e.Languages.All).Distinct().ToArray()
            };
            info.Provisioned = primary.All.Concat(info.Provisioned.Where(l => !primary.All.Contains(l))).ToArray();

            var selection = Languages.Order(Languages.Resolve(_settings.Languages, info), info);
            var changed = _languageInfo == null || !selection.SequenceEqual(_languages);
            _languageInfo = info;
            _languages = selection;
            if (changed)
            {
                RebuildColumns(_gridEntities, false);
                RebuildColumns(_gridFields, true);
                ApplyTheme();
            }
            RebuildLanguageMenu();
        }

        private static EnvLoadResult LoadEnvironment(DataverseEnvironment env, List<string> names, bool full)
        {
            var result = new EnvLoadResult { Env = env };
            try
            {
                result.Entities = MetadataHelper.RetrieveEntities(env.Service, names, EntityProperties);
            }
            catch (Exception ex)
            {
                result.Error = ex;
            }
            if (!full) return result;

            try
            {
                env.Languages = MetadataHelper.RetrieveLanguages(env.Service);
            }
            catch
            {
                // languages are optional – display names just stay empty
            }

            result.Org = ReadOrgAudit(env.Service);
            return result;
        }

        private async Task LoadAttributesAsync(IList<AuditEntityRow> rows)
        {
            rows = rows.Where(r => !r.AttributesLoaded && !r.AttributesLoading).ToList();
            if (rows.Count == 0) return;
            foreach (var r in rows) r.AttributesLoading = true;
            UpdateFieldsTitle();

            var envs = _envs.ToList();
            try
            {
                using (BeginOperation(rows.Count == 1 ? $"Loading the columns of {rows[0].LogicalName} …" : $"Loading the columns of {rows.Count} table(s) …", ColumnArea,
                           $"Audit setting of every column in {string.Join(", ", envs.Select(e => e.Name))}." + (rows.Count == 1 ? " You can pick another table on the left meanwhile." : "")))
                {
                    var results = await Task.WhenAll(envs.Select(env => Task.Run(() =>
                    {
                        var names = rows.Where(r => r.Flag(env).Exists).Select(r => r.LogicalName).ToList();
                        if (names.Count == 0) return (env, metas: new EntityMetadata[0], error: (Exception)null);
                        try
                        {
                            return (env, metas: MetadataHelper.RetrieveEntities(env.Service, names, new[] { "LogicalName" }, AttributeProperties), error: (Exception)null);
                        }
                        catch (Exception ex)
                        {
                            return (env, metas: (EntityMetadata[])null, error: ex);
                        }
                    })));

                    var slice = Stopwatch.StartNew();
                    foreach (var (env, metas, error) in results)
                    {
                        if (error != null)
                        {
                            _log.Error($"[{env.Name}] Loading columns failed: {MetadataHelper.ErrorText(error)}");
                            continue;
                        }
                        foreach (var em in metas)
                        {
                            if (slice.ElapsedMilliseconds > 40)
                            {
                                await Task.Delay(1); // hundreds of tables: let XrmToolBox breathe in between
                                slice.Restart();
                            }
                            if (!_entities.TryGetValue(em.LogicalName, out var entityRow)) continue;
                            foreach (var am in em.Attributes.Where(MetadataHelper.IsRelevantAttribute))
                            {
                                if (!entityRow.Attributes.TryGetValue(am.LogicalName, out var ar))
                                {
                                    ar = new AuditAttributeRow
                                    {
                                        Entity = entityRow,
                                        LogicalName = am.LogicalName,
                                        IsCustom = am.IsCustomAttribute == true,
                                        TypeName = MetadataHelper.FriendlyType(am)
                                    };
                                    entityRow.Attributes[am.LogicalName] = ar;
                                }
                                MetadataHelper.MergeLabels(ar.Labels, am.DisplayName);
                                var value = am.IsAuditEnabled?.Value ?? false;
                                ar.Flags[env] = new AuditFlag
                                {
                                    Exists = true,
                                    CanChange = am.IsAuditEnabled?.CanBeChanged ?? false,
                                    Original = value,
                                    Current = value,
                                    MetadataId = am.MetadataId ?? Guid.Empty
                                };
                            }
                        }
                    }
                }
            }
            finally
            {
                foreach (var r in rows)
                {
                    r.AttributesLoaded = true;
                    r.AttributesLoading = false;
                }
            }

            // the filters “Only differences” / “Hide locked” also look at the columns – then the list can change;
            // otherwise only the loaded tables' rows (tooltips, ≠) – no full refill per clicked table
            if (_btnOnlyDiff.Checked || _btnHideLocked.Checked)
            {
                FillEntityGrid();
            }
            else
            {
                var loaded = new HashSet<AuditEntityRow>(rows);
                foreach (DataGridViewRow row in _gridEntities.Rows)
                    if (row.Tag is AuditEntityRow entity && loaded.Contains(entity)) UpdateRowVisuals(_gridEntities, row);
            }
            if (_selectedEntity != null && rows.Contains(_selectedEntity)) FillFieldGrid();
        }

        #endregion

        #region Grid filling

        private void RefreshGrids()
        {
            FillEntityGrid();
            FillFieldGrid();
        }

        private IEnumerable<AuditEntityRow> FilteredEntities()
        {
            var search = _txtEntitySearch.Text.Trim();
            return _entities.Values
                .Where(e => e.Matches(search) && (_scope == null || _scope.ContainsEntity(e.LogicalName)))
                .Where(e => !_btnOnlyDiff.Checked
                            || e.HasDifference(_envs)
                            || e.Attributes.Values.Any(a => a.HasDifference(_envs)))
                .Where(e => !_btnHideLocked.Checked || !e.IsLockedEverywhere(_envs))
                .OrderBy(e => e.LogicalName);
        }

        private IEnumerable<AuditAttributeRow> FilteredAttributes(AuditEntityRow entity)
        {
            var search = _txtFieldSearch.Text.Trim();
            return entity.Attributes.Values
                .Where(a => a.Matches(search) && (_scope == null || _scope.ContainsAttribute(entity.LogicalName, a.LogicalName)))
                .Where(a => !_btnOnlyDiff.Checked || a.HasDifference(_envs))
                .Where(a => !_btnHideLocked.Checked || !a.IsLockedEverywhere(_envs))
                .OrderBy(a => a.LogicalName);
        }

        private void FillEntityGrid()
        {
            _filling = true;
            try
            {
                var rows = FilteredEntities().Select(e => CreateRow(_gridEntities, e)).ToArray();
                UiHelpers.Refill(_gridEntities, rows);
                _lblEntitiesTitle.Text = _entities.Count == 0 ? "Tables" : $"Tables ({rows.Length} of {_entities.Count})";
            }
            finally
            {
                _filling = false;
            }

            var current = _gridEntities.CurrentRow?.Tag as AuditEntityRow;
            if (current != _selectedEntity)
            {
                _selectedEntity = current;
                ShowFields();
            }
        }

        private void ShowFields()
        {
            if (_selectedEntity != null && !_selectedEntity.AttributesLoaded)
            {
                _gridFields.Rows.Clear();
                UpdateFieldsTitle();
                if (!_selectedEntity.AttributesLoading) _ = LoadAttributesAsync(new[] { _selectedEntity });
                return;
            }
            FillFieldGrid();
        }

        private void FillFieldGrid()
        {
            _filling = true;
            try
            {
                var rows = _selectedEntity == null || !_selectedEntity.AttributesLoaded
                    ? new DataGridViewRow[0]
                    : FilteredAttributes(_selectedEntity).Select(a => CreateRow(_gridFields, a)).ToArray();
                UiHelpers.Refill(_gridFields, rows);
            }
            finally
            {
                _filling = false;
            }
            UpdateFieldsTitle();
        }

        private void UpdateFieldsTitle()
        {
            var e = _selectedEntity;
            if (e == null) { _lblFieldsTitle.Text = "Columns – select a table on the left"; return; }
            var label = e.AnyLabel(_languages);
            var name = string.IsNullOrEmpty(label) ? e.LogicalName : $"{label} ({e.LogicalName})";
            _lblFieldsTitle.Text = e.AttributesLoaded
                ? $"Columns of {name} – {_gridFields.RowCount} of {e.Attributes.Count}"
                : $"Columns of {name} – loading …";
        }

        private DataGridViewRow CreateRow(DataGridView grid, AuditRowBase item)
        {
            var row = new DataGridViewRow { Tag = item };
            row.CreateCells(grid);
            row.Cells[grid.Columns["diff"].Index].Value = item.HasDifference(_envs) ? "≠" : "";
            row.Cells[grid.Columns["logical"].Index].Value = item.LogicalName;
            row.Cells[grid.Columns["origin"].Index].Value = item.IsCustom ? "Custom" : "System";
            if (item is AuditAttributeRow attr) row.Cells[grid.Columns["type"].Index].Value = attr.TypeName;
            foreach (var lcid in _languages)
                row.Cells[grid.Columns[LabelColumnPrefix + lcid].Index].Value = item.Label(lcid);

            for (var i = 0; i < _envs.Count; i++)
            {
                var env = _envs[i];
                var index = grid.Columns[EnvColumnPrefix + i].Index;
                var flag = item.Flag(env);
                if (!flag.Exists)
                    row.Cells[index] = new DataGridViewTextBoxCell { Value = "–" };
                else
                    row.Cells[index].Value = flag.Current;
                row.Cells[index].ToolTipText = FlagTooltip(item, env);
            }
            return row;
        }

        private void UpdateRowVisuals(DataGridView grid, DataGridViewRow row)
        {
            if (!(row.Tag is AuditRowBase item)) return;
            row.Cells[grid.Columns["diff"].Index].Value = item.HasDifference(_envs) ? "≠" : "";
            for (var i = 0; i < _envs.Count; i++)
            {
                var cell = row.Cells[grid.Columns[EnvColumnPrefix + i].Index];
                var flag = item.Flag(_envs[i]);
                if (flag.Exists && cell is DataGridViewCheckBoxCell && !Equals(cell.Value, flag.Current)) cell.Value = flag.Current;
                cell.ToolTipText = FlagTooltip(item, _envs[i]);
            }
            grid.InvalidateRow(row.Index);
        }

        private string FlagTooltip(AuditRowBase item, DataverseEnvironment env)
        {
            var flag = item.Flag(env);
            var what = item is AuditEntityRow ? "Table" : "Column";
            if (!flag.Exists) return $"{what} does not exist in {env.Name}.";

            var sb = new StringBuilder();
            sb.Append($"{env.Name}: auditing {(flag.Current ? "ON" : "off")}");
            if (flag.IsSaving) sb.Append("  (saving …)");
            else if (flag.IsDirty) sb.Append($"  (staged – saved value is “{(flag.Original ? "on" : "off")}”)");
            if (!flag.CanChange) sb.Append("\nLocked: managed property IsAuditEnabled.CanBeChanged = false.");
            if (item is AuditEntityRow entity && entity.AttributesLoaded)
            {
                var attrs = entity.Attributes.Values.Select(a => a.Flag(env)).Where(f => f.Exists).ToList();
                sb.Append($"\nAudited columns: {attrs.Count(f => f.Current)} of {attrs.Count}");
            }
            if (item is AuditAttributeRow attr && !attr.Entity.Flag(env).Current)
                sb.Append("\nNote: the table itself is not audited here – column auditing only takes effect when the table is audited too.");
            if (_orgAudit.TryGetValue(env, out var org) && org.Error == null && !org.IsAuditEnabled)
                sb.Append("\n⚠ Organization-wide auditing is OFF.");
            if (flag.Error != null) sb.Append("\n\nError on last save: ").Append(flag.Error);
            return sb.ToString();
        }

        #endregion

        #region Grid events

        private void Grid_CellFormatting(object sender, DataGridViewCellFormattingEventArgs e)
        {
            if (e.RowIndex < 0) return;
            var grid = (DataGridView)sender;
            var column = grid.Columns[e.ColumnIndex];
            if (!(grid.Rows[e.RowIndex].Tag is AuditRowBase item)) return;

            switch (column.Name)
            {
                case "diff":
                    e.CellStyle.ForeColor = UiTheme.WarnText;
                    e.CellStyle.Font = UiTheme.Bold;
                    e.CellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
                    if (Equals(e.Value, "≠"))
                    {
                        e.CellStyle.BackColor = UiTheme.WarnBack;
                        e.CellStyle.SelectionBackColor = UiTheme.SelectedOf(UiTheme.WarnBack);
                        e.CellStyle.SelectionForeColor = UiTheme.WarnText;
                    }
                    return;
                case "logical":
                    e.CellStyle.Font = UiTheme.Mono;
                    return;
                case "origin":
                case "type":
                    e.CellStyle.ForeColor = UiTheme.TextSecondary;
                    return;
            }

            if (column.Name.StartsWith(LabelColumnPrefix, StringComparison.Ordinal))
            {
                // no display name in this language (e.g. only created in English): show the one of another language, greyed
                if (!string.IsNullOrEmpty(e.Value as string) || item.Labels.Count == 0) return;
                var fallback = item.AnyLabel(_languages);
                if (fallback.Length == 0) return;
                var from = item.Labels.First(p => p.Value == fallback).Key;
                e.Value = fallback;
                e.CellStyle.ForeColor = UiTheme.TextSecondary;
                e.CellStyle.Font = UiTheme.Italic;
                e.FormattingApplied = true;
                var cell = grid.Rows[e.RowIndex].Cells[e.ColumnIndex];
                var tip = $"No display name in {Languages.Name(int.Parse(column.Name.Substring(LabelColumnPrefix.Length)))} – shown in grey: {Languages.Name(from)}.";
                if (cell.ToolTipText != tip) cell.ToolTipText = tip;
                return;
            }

            if (!(column.Tag is DataverseEnvironment env)) return;
            var flag = item.Flag(env);
            Color back;
            if (!flag.Exists) back = UiTheme.MissingBack;
            else if (flag.IsSaving) back = UiTheme.SavingBack;
            else if (flag.Error != null) back = UiTheme.ErrorBack;
            else if (flag.IsDirty) back = UiTheme.PendingBack;
            else if (flag.Current) back = UiTheme.OnBack;
            else back = UiTheme.Surface;

            e.CellStyle.BackColor = back;
            e.CellStyle.SelectionBackColor = UiTheme.SelectedOf(back);
            e.CellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
            e.CellStyle.ForeColor = !flag.Exists || !flag.CanChange ? UiTheme.TextDisabled : UiTheme.TextPrimary;
        }

        private void Grid_CellBeginEdit(object sender, DataGridViewCellCancelEventArgs e)
        {
            var grid = (DataGridView)sender;
            if (_busy)
            {
                // while saving you can keep working – only a running load blocks editing
                e.Cancel = true;
                SetStatus("Please wait until loading has finished.");
                return;
            }
            if (!(grid.Columns[e.ColumnIndex].Tag is DataverseEnvironment env) || !(grid.Rows[e.RowIndex].Tag is AuditRowBase item))
            {
                e.Cancel = true;
                return;
            }
            var flag = item.Flag(env);
            if (!flag.Exists || !flag.CanChange)
            {
                e.Cancel = true;
                SetStatus(!flag.Exists ? $"{item.LogicalName} does not exist in {env.Name}." : $"Auditing of {item.LogicalName} cannot be changed in {env.Name}.");
            }
        }

        private void Grid_CellValueChanged(object sender, DataGridViewCellEventArgs e)
        {
            if (_filling || e.RowIndex < 0) return;
            var grid = (DataGridView)sender;
            if (!(grid.Columns[e.ColumnIndex].Tag is DataverseEnvironment env)) return;
            var row = grid.Rows[e.RowIndex];
            if (!(row.Tag is AuditRowBase item)) return;

            var flag = item.Flag(env);
            var value = row.Cells[e.ColumnIndex].Value is bool b && b;
            if (!flag.Exists || flag.Current == value) return;

            flag.Current = value;
            flag.Error = null;
            UpdateRowVisuals(grid, row);
            if (item is AuditAttributeRow) RefreshEntityRow(_selectedEntity);
            UpdatePendingCount();
        }

        private void RefreshEntityRow(AuditEntityRow entity)
        {
            if (entity == null) return;
            var row = _gridEntities.Rows.Cast<DataGridViewRow>().FirstOrDefault(r => ReferenceEquals(r.Tag, entity));
            if (row == null) return;
            _filling = true;
            try { UpdateRowVisuals(_gridEntities, row); }
            finally { _filling = false; }
        }

        private void GridEntities_SelectionChanged(object sender, EventArgs e)
        {
            if (_filling) return;
            var current = _gridEntities.CurrentRow?.Tag as AuditEntityRow;
            if (current == _selectedEntity) return;
            _selectedEntity = current;
            ShowFields();
        }

        private void Grid_ColumnHeaderMouseClick(object sender, DataGridViewCellMouseEventArgs e)
        {
            if (e.Button != MouseButtons.Right) return;
            var grid = (DataGridView)sender;
            if (!(grid.Columns[e.ColumnIndex].Tag is DataverseEnvironment env)) return;
            if (_busy) return;

            var what = grid == _gridEntities ? "tables" : "columns";
            var menu = new ContextMenuStrip { Font = UiTheme.Regular };
            menu.Items.Add($"Enable auditing for all visible {what} in {env.Name}", null, (s, a) => SetAllVisible(grid, env, true));
            menu.Items.Add($"Disable auditing for all visible {what} in {env.Name}", null, (s, a) => SetAllVisible(grid, env, false));
            menu.Items.Add(new ToolStripSeparator());
            var undo = menu.Items.Add($"Undo staged changes of visible {what} in {env.Name}", null, (s, a) => RevertVisible(grid, env));
            undo.Enabled = !_saving;
            if (_saving) undo.ToolTipText = "Available again when the running save has finished.";
            UiTheme.ApplyToolStrip(menu);
            menu.Closed += (s, a) => BeginInvoke(new Action(menu.Dispose));
            menu.Show(Cursor.Position);
        }

        #endregion

        #region Solutions, change log, audit data

        private string SolutionForSave =>
            _scope != null && !_scope.Solution.IsManaged && _addToSolution ? _scope.Solution.UniqueName : null;

        private void RebuildSolutionMenu()
        {
            Menus.FillSolutionMenu(_ddSolution, _solutions, _scope?.Solution, _settings.ChoiceFor(PrimaryUrl)?.Solutions,
                _addToSolution, SelectSolution, add => _addToSolution = add);
        }

        private string PrimaryUrl => _envs.FirstOrDefault(e => e.IsPrimary)?.Url;

        /// <summary>Remembers the tables / solution of the main environment for the next start (nothing is loaded automatically then).</summary>
        private void Remember(Action<ToolSettings, string> change)
        {
            var url = PrimaryUrl;
            if (string.IsNullOrEmpty(url)) return;
            change(_settings, url);
            _settings.Save(typeof(AuditManagerPlugin));
        }

        /// <summary>Status after connecting: points to the last choice in the main environment.</summary>
        private string ConnectedHint()
        {
            var choice = _settings.ChoiceFor(PrimaryUrl);
            var last = choice != null && choice.SolutionActive && choice.Solutions.Count > 0
                ? _solutions?.FirstOrDefault(s => s.Id == choice.Solutions[0]) : null;
            if (last != null)
                return $"{_envs.Count} environment(s) connected – last time you worked with the solution “{last.FriendlyName}”: Solution → Recently used. Or click Load for the tables shown.";
            return choice?.Tables != null
                ? $"{_envs.Count} environment(s) connected – “Tables:” shows your last choice (empty = all). Click Load."
                : $"{_envs.Count} environment(s) connected – click Load.";
        }

        /// <summary>Solutions are read from the main environment (where you develop).</summary>
        private async void LoadSolutions()
        {
            var primary = _envs.FirstOrDefault(e => e.IsPrimary);
            if (primary == null) return;
            try
            {
                var list = await Task.Run(() => Solutions.Retrieve(primary.Service));
                if (!_envs.Contains(primary)) return;
                _solutions = list;
            }
            catch (Exception ex)
            {
                if (!_envs.Contains(primary)) return;
                _log.Warn($"[{primary.Name}] Could not read the solutions: {MetadataHelper.ErrorText(ex)}");
                _solutions = new List<SolutionInfo>();
            }
            RebuildSolutionMenu();
            if (!_busy && _entities.Count == 0) SetStatus(ConnectedHint());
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
                Remember((s, url) => s.RememberSolution(url, null));
                RebuildSolutionMenu();
                RefreshGrids();
                return;
            }
            var primary = _envs.FirstOrDefault(e => e.IsPrimary);
            if (primary == null) return;
            try
            {
                // remembered per connection – choosing the same solution again is instant
                if (!_scopeCache.TryGetValue(solution.Id, out var scope))
                {
                    var watch = Stopwatch.StartNew();
                    using (BeginOperation($"Reading the solution “{solution.FriendlyName}” …", ContentArea,
                               "Which tables and columns belong to it. Read once – choosing it again is instant."))
                    {
                        scope = await Task.Run(() => Solutions.ResolveScope(primary.Service, solution));
                    }
                    _scopeCache[solution.Id] = scope;
                    _log.Info($"Solution components read in {watch.Elapsed.TotalSeconds:0.0} s.");
                }
                if (!_envs.Contains(primary)) return;
                _scope = scope;
                Remember((s, url) => s.RememberSolution(url, solution.Id));
                _log.Info($"Solution “{solution.FriendlyName}”: {scope.Entities.Count} table(s), {scope.Attributes.Count} single column(s)"
                          + (solution.IsManaged ? " – managed: filter only." : _addToSolution ? $" – saved changes in {primary.Name} are added to it." : "."));
                _txtFilter.Text = string.Empty;
                RebuildSolutionMenu();
                // tables read before (all, or another solution) stay – only the missing ones are read
                if (scope.Entities.Count > 0)
                {
                    await LoadTablesAsync(scope.EntityNames.ToList(), false);
                }
                else
                {
                    _log.Warn($"The solution “{solution.FriendlyName}” contains no tables.");
                    SetStatus($"The solution “{solution.FriendlyName}” contains no tables.");
                    RefreshGrids();
                }
            }
            catch (Exception ex)
            {
                _log.Error($"Reading solution “{solution.FriendlyName}” failed: {MetadataHelper.ErrorText(ex)}");
            }
        }

        private static string OnOff(bool value) => value ? "on" : "off";

        private static string Days(int? days) => days == null ? "?" : days < 0 ? "forever" : $"{days} days";

        private void LogChange(AuditChange change, string error, string solution)
        {
            _changeLog.Add(new ChangeLogEntry
            {
                Environment = change.Env.Name,
                EnvironmentUrl = change.Env.Url,
                Table = change.Entity.LogicalName,
                Component = change.Attribute == null ? "Table auditing" : "Column auditing",
                Where = change.Display,
                OldValue = OnOff(change.Flag.Original),
                NewValue = OnOff(change.NewValue),
                Result = error == null ? "Saved" : "Error: " + error,
                Solution = solution
            });
        }

        private void RebuildAuditDataMenu()
        {
            _ddAuditData.DropDownItems.Clear();
            if (_envs.Count == 0)
            {
                _ddAuditData.DropDownItems.Add(new ToolStripMenuItem("Connect to an environment first") { Enabled = false });
            }
            else
            {
                _ddAuditData.DropDownItems.Add(new ToolStripMenuItem("Export comparison (CSV)…", null, (s, e) => ExportComparison())
                {
                    ToolTipText = "The audit settings of the tables shown (and all their columns) in every environment side by side –\nfor documentation or sign-off. Uses the current filters (solution, search, Only differences, Hide locked)."
                });
                _ddAuditData.DropDownItems.Add(new ToolStripSeparator());
            }
            foreach (var env in _envs)
            {
                var menu = new ToolStripMenuItem(env.Name);
                menu.DropDownItems.AddRange(AuditDataItems(env));
                _ddAuditData.DropDownItems.Add(menu);
            }
            UiTheme.ApplyMenu(_ddAuditData);
        }

        /// <summary>Asks for a file and writes the comparison report.</summary>
        private async void ExportComparison()
        {
            if (_envs.Count == 0 || _entities.Count == 0)
            {
                MessageBox.Show(this, "Load tables first – the report contains the tables shown in the list.", "Export comparison", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (!FilteredEntities().Any())
            {
                MessageBox.Show(this, "No tables are shown with the current filters.", "Export comparison", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            string path;
            using (var dialog = new SaveFileDialog { Filter = "CSV (Excel)|*.csv", FileName = $"AuditComparison_{DateTime.Now:yyyy-MM-dd}.csv" })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                path = dialog.FileName;
            }
            try
            {
                await ExportComparisonAsync(path);
            }
            catch (Exception ex)
            {
                _log.Error("Export failed: " + MetadataHelper.ErrorText(ex));
            }
        }

        /// <summary>
        /// Writes the audit settings of the shown tables and all their columns for every environment side by side
        /// (CSV, e.g. for documentation or sign-off). Columns not read yet are read first. Returns the number of rows.
        /// </summary>
        internal async Task<int> ExportComparisonAsync(string path)
        {
            var tables = FilteredEntities().ToList();
            await LoadAttributesAsync(tables.Where(t => !t.AttributesLoaded).ToList());
            var envs = _envs.ToList();

            string Value(AuditRowBase item, DataverseEnvironment env)
            {
                var flag = item.Flag(env);
                if (!flag.Exists) return "–";
                return (flag.Current ? "On" : "Off") + (flag.IsDirty ? " (not saved)" : "") + (flag.CanChange ? "" : " (locked)");
            }

            string Notes(AuditRowBase item)
            {
                var notes = new List<string>();
                var missing = envs.Where(e => !item.Flag(e).Exists).Select(e => e.Name).ToList();
                if (missing.Count > 0) notes.Add("Missing in " + string.Join(", ", missing));
                if (item is AuditAttributeRow attr)
                {
                    var tableOff = envs.Where(e => attr.Flag(e).Exists && attr.Flag(e).Current && !attr.Entity.Flag(e).Current).Select(e => e.Name).ToList();
                    if (tableOff.Count > 0) notes.Add("Table not audited in " + string.Join(", ", tableOff) + " – the column setting has no effect there");
                }
                return string.Join("; ", notes);
            }

            IEnumerable<string> Row(AuditEntityRow table, AuditAttributeRow column)
            {
                AuditRowBase item = (AuditRowBase)column ?? table;
                var cells = new List<string>
                {
                    table.LogicalName, table.AnyLabel(_languages),
                    column?.LogicalName ?? "", column?.AnyLabel(_languages) ?? "",
                    column == null ? "Table" : column.TypeName, item.IsCustom ? "Custom" : "System"
                };
                cells.AddRange(envs.Select(e => Value(item, e)));
                cells.Add(item.HasDifference(envs) ? "yes" : "");
                cells.Add(Notes(item));
                return cells;
            }

            var header = new List<string> { "Table", "Table display name", "Column", "Column display name", "Type", "Origin" };
            header.AddRange(envs.Select(e => $"{e.Name} ({e.Url})"));
            header.Add("Differs");
            header.Add("Notes");

            var rows = new List<IEnumerable<string>>();
            // organization-wide auditing first – without it nothing is audited
            var org = envs.Select(e => _orgAudit.TryGetValue(e, out var o) && o.Error == null ? (o.IsAuditEnabled ? "On" : "Off") : "?").ToList();
            rows.Add(new[] { "(organization)", "Organization-wide auditing", "", "", "Organization", "" }
                .Concat(org).Concat(new[] { org.Distinct().Count() > 1 ? "yes" : "", "" }));
            var slice = Stopwatch.StartNew();
            foreach (var table in tables)
            {
                if (slice.ElapsedMilliseconds > 40)
                {
                    await Task.Delay(1); // thousands of columns: let XrmToolBox breathe in between
                    slice.Restart();
                }
                rows.Add(Row(table, null));
                foreach (var column in table.Attributes.Values
                             .Where(a => _scope == null || _scope.ContainsAttribute(table.LogicalName, a.LogicalName))
                             .Where(a => !_btnOnlyDiff.Checked || a.HasDifference(envs))
                             .Where(a => !_btnHideLocked.Checked || !a.IsLockedEverywhere(envs))
                             .OrderBy(a => a.LogicalName))
                    rows.Add(Row(table, column));
            }
            var columns = rows.Count - 1 - tables.Count;
            await Task.Run(() => Csv.Write(path, header, rows));
            _log.Success($"Comparison exported: {tables.Count} table(s), {columns} column(s), {envs.Count} environment(s) → {path}");
            return rows.Count;
        }

        /// <summary>The audit data actions of one environment (toolbar menu and the “Audit data” link on each environment chip).</summary>
        private ToolStripItem[] AuditDataItems(DataverseEnvironment env) => new ToolStripItem[]
        {
            new ToolStripMenuItem("Organization audit settings…", null, (s, e) => EditOrgSettings(env)) { ToolTipText = "Auditing on/off, log user access, how long audit data is kept" },
            new ToolStripMenuItem("Audit log size per table…", null, (s, e) => ShowAuditLogSize(env)) { ToolTipText = "How many audit records each table has" },
            new ToolStripMenuItem("Audit history of a record…", null, (s, e) => ShowRecordHistory(env)) { ToolTipText = "Who changed what and when – for one record (ID or URL)" }
        };

        private void ShowAuditDataMenu(DataverseEnvironment env, Control anchor)
        {
            var menu = new ContextMenuStrip();
            menu.Items.AddRange(AuditDataItems(env));
            UiTheme.ApplyMenu(menu);
            menu.Closed += (s, e) => BeginInvoke(new Action(menu.Dispose));
            menu.Show(anchor, new Point(0, anchor.Height));
        }

        /// <summary>Organization-wide audit settings (auditing on/off, user access, retention).</summary>
        private static OrgAuditInfo ReadOrgAudit(IOrganizationService service)
        {
            var info = new OrgAuditInfo();
            try
            {
                var query = new QueryExpression("organization")
                {
                    ColumnSet = new ColumnSet("organizationid", "isauditenabled", "isuseraccessauditenabled"),
                    TopCount = 1
                };
                var org = service.RetrieveMultiple(query).Entities.FirstOrDefault();
                if (org != null)
                {
                    info.OrganizationId = org.Id;
                    info.IsAuditEnabled = org.GetAttributeValue<bool>("isauditenabled");
                    info.IsUserAccessAuditEnabled = org.GetAttributeValue<bool>("isuseraccessauditenabled");
                }
            }
            catch (Exception ex)
            {
                info.Error = MetadataHelper.ErrorText(ex);
                return info;
            }

            try
            {
                // retention exists in Dataverse online only – read separately so older versions still load
                var org = service.Retrieve("organization", info.OrganizationId, new ColumnSet("auditretentionperiodv2"));
                if (org.Contains("auditretentionperiodv2")) info.RetentionDays = org.GetAttributeValue<int>("auditretentionperiodv2");
            }
            catch
            {
                info.RetentionDays = null;
            }
            return info;
        }

        private async void EditOrgSettings(DataverseEnvironment env)
        {
            if (!_orgAudit.TryGetValue(env, out var org) || org.Error != null || org.OrganizationId == Guid.Empty)
            {
                // not loaded yet (no “Load” clicked) – read just the organization settings
                SetStatus($"Reading the organization settings of {env.Name} …");
                org = await Task.Run(() => ReadOrgAudit(env.Service));
                SetStatus(null);
                if (org.Error != null || org.OrganizationId == Guid.Empty)
                {
                    MessageBox.Show(this, $"The organization settings of {env.Name} could not be read:\n\n{org.Error ?? "no organization record"}",
                        "Organization audit settings", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                _orgAudit[env] = org;
                RenderEnvBar();
            }
            using (var dialog = new OrgSettingsDialog(env.Name, org.IsAuditEnabled, org.IsUserAccessAuditEnabled, org.RetentionDays))
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;

                var update = new Entity("organization", org.OrganizationId);
                var changes = new List<(string what, string oldValue, string newValue)>();
                if (dialog.AuditEnabled != org.IsAuditEnabled)
                {
                    update["isauditenabled"] = dialog.AuditEnabled;
                    changes.Add(("Organization auditing", OnOff(org.IsAuditEnabled), OnOff(dialog.AuditEnabled)));
                }
                if (dialog.UserAccess != org.IsUserAccessAuditEnabled)
                {
                    update["isuseraccessauditenabled"] = dialog.UserAccess;
                    changes.Add(("Log user access", OnOff(org.IsUserAccessAuditEnabled), OnOff(dialog.UserAccess)));
                }
                if (dialog.RetentionDays.HasValue && dialog.RetentionDays != org.RetentionDays)
                {
                    update["auditretentionperiodv2"] = dialog.RetentionDays.Value;
                    changes.Add(("Audit retention", Days(org.RetentionDays), Days(dialog.RetentionDays)));
                }
                if (changes.Count == 0) return;
                if (!Dialogs.Confirm(this, $"Change in “{env.Name}”?\n\n" + string.Join("\n", changes.Select(c => $"• {c.what}: {c.oldValue} → {c.newValue}"))
                                           + (env.LooksLikeProduction ? "\n\n⚠ This looks like a PRODUCTION environment." : ""),
                        "Organization audit settings", env.LooksLikeProduction)) return;

                string error = null;
                try
                {
                    using (BeginOperation($"[{env.Name}] Saving organization audit settings …", ContentArea, "Auditing, user access logging and retention."))
                    {
                        await Task.Run(() => env.Service.Update(update));
                    }
                    org.IsAuditEnabled = dialog.AuditEnabled;
                    org.IsUserAccessAuditEnabled = dialog.UserAccess;
                    if (dialog.RetentionDays.HasValue) org.RetentionDays = dialog.RetentionDays;
                    _log.Success($"[{env.Name}] Organization audit settings saved: " + string.Join(", ", changes.Select(c => $"{c.what} {c.newValue}")));
                    RenderEnvBar();
                }
                catch (Exception ex)
                {
                    error = MetadataHelper.ErrorText(ex);
                    _log.Error($"[{env.Name}] Saving organization audit settings failed: {error}");
                }
                foreach (var c in changes)
                {
                    _changeLog.Add(new ChangeLogEntry
                    {
                        Environment = env.Name,
                        EnvironmentUrl = env.Url,
                        Table = "organization",
                        Component = "Organization setting",
                        Where = c.what,
                        OldValue = c.oldValue,
                        NewValue = c.newValue,
                        Result = error == null ? "Saved" : "Error: " + error
                    });
                }
            }
        }

        private async void ShowAuditLogSize(DataverseEnvironment env)
        {
            List<AuditCount> rows;
            try
            {
                var known = _entities.Keys.ToList();
                var languages = _languages.ToList();
                using (BeginOperation($"[{env.Name}] Counting audit records …", ContentArea, "Per table – with a large audit log this can take a while."))
                {
                    rows = await Task.Run(() => CountAuditRecords(env.Service, known, languages));
                }
            }
            catch (Exception ex)
            {
                _log.Error($"[{env.Name}] Counting audit records failed: {MetadataHelper.ErrorText(ex)}");
                return;
            }

            using (var dialog = new GridDialog($"Audit log size – {env.Name}",
                       "Number of audit records per table. Audit data counts against the log capacity – the size in GB is shown in the Power Platform admin center → Capacity. " +
                       "Dataverse cannot count more than 50,000 records per table in one query; those are shown as “> 50,000”.",
                       new[] { "Table", "*Display name", "Audit records" }, false))
            {
                foreach (var row in rows.OrderByDescending(r => r.More).ThenByDescending(r => r.Count))
                    dialog.AddRow(row, false, row.Table, row.Display, row.More ? "> 50,000" : row.Count.ToString("N0"));
                dialog.AddExportButton($"audit-log-size-{env.Name}-{DateTime.Now:yyyyMMdd}.csv");
                dialog.AddButton("Close", true, null, true);
                dialog.ShowDialog(this);
            }
        }

        private sealed class AuditCount
        {
            public string Table;
            public string Display;
            public long Count;
            public bool More;
        }

        private sealed class TableInfo
        {
            public string LogicalName;
            public string Display;
            public bool Audited;
        }

        /// <summary>
        /// All tables of the environment by type code – the audit log stores the table as a number (objecttypecode).
        /// Display name: first of the shown languages that has one, otherwise any language.
        /// </summary>
        private static Dictionary<int, TableInfo> TablesByTypeCode(IOrganizationService service, IList<int> languages)
        {
            var query = new EntityQueryExpression
            {
                Criteria = new MetadataFilterExpression(LogicalOperator.And),
                Properties = new MetadataPropertiesExpression("LogicalName", "ObjectTypeCode", "DisplayName", "IsAuditEnabled")
            };
            var response = (RetrieveMetadataChangesResponse)service.Execute(new RetrieveMetadataChangesRequest { Query = query });
            var result = new Dictionary<int, TableInfo>();
            foreach (var em in response.EntityMetadata.Where(e => e.ObjectTypeCode.HasValue))
            {
                var labels = MetadataHelper.LabelsOf(em.DisplayName);
                result[em.ObjectTypeCode.Value] = new TableInfo
                {
                    LogicalName = em.LogicalName,
                    Display = languages.Select(l => labels.TryGetValue(l, out var t) ? t : null).Concat(labels.Values)
                        .FirstOrDefault(t => !string.IsNullOrWhiteSpace(t)) ?? string.Empty,
                    Audited = em.IsAuditEnabled?.Value == true
                };
            }
            return result;
        }

        /// <summary>Audit records per table – one aggregate query, or per table when there are too many records.</summary>
        private static List<AuditCount> CountAuditRecords(IOrganizationService service, List<string> loadedTables, IList<int> languages)
        {
            Dictionary<int, TableInfo> tables;
            try { tables = TablesByTypeCode(service, languages); }
            catch { tables = new Dictionary<int, TableInfo>(); } // names are only a help
            var byName = tables.Values.GroupBy(t => t.LogicalName, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            const string all = "<fetch aggregate='true'><entity name='audit'><attribute name='objecttypecode' groupby='true' alias='table' />" +
                               "<attribute name='auditid' aggregate='count' alias='count' /></entity></fetch>";
            try
            {
                var result = new List<AuditCount>();
                foreach (var e in service.RetrieveMultiple(new FetchExpression(all)).Entities)
                {
                    var value = e.GetAttributeValue<AliasedValue>("table")?.Value;
                    // depending on the version the table comes as type code (OptionSetValue/int) or as logical name
                    TableInfo info = null;
                    var code = value is OptionSetValue option ? option.Value : value is int number ? number : (int?)null;
                    if (code.HasValue) tables.TryGetValue(code.Value, out info);
                    else if (value is string name) byName.TryGetValue(name, out info);
                    e.FormattedValues.TryGetValue("table", out var formatted);
                    result.Add(new AuditCount
                    {
                        Table = info?.LogicalName ?? (value as string) ?? (code.HasValue ? $"type code {code}" : "?"),
                        Display = info?.Display ?? formatted ?? string.Empty,
                        Count = Convert.ToInt64(e.GetAttributeValue<AliasedValue>("count")?.Value ?? 0)
                    });
                }
                return result;
            }
            catch (Exception ex) when (IsAggregateLimit(ex))
            {
                // too many audit records for one aggregate: count per table (tables with auditing on + the loaded ones)
                var names = tables.Values.Where(t => t.Audited).Select(t => t.LogicalName)
                    .Concat(loadedTables).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var result = new List<AuditCount>();
                foreach (var table in names)
                {
                    var one = "<fetch aggregate='true'><entity name='audit'><attribute name='auditid' aggregate='count' alias='count' />" +
                              $"<filter><condition attribute='objecttypecode' operator='eq' value='{table}' /></filter></entity></fetch>";
                    var row = new AuditCount { Table = table, Display = byName.TryGetValue(table, out var info) ? info.Display : string.Empty };
                    try
                    {
                        row.Count = Convert.ToInt64(service.RetrieveMultiple(new FetchExpression(one)).Entities.FirstOrDefault()?.GetAttributeValue<AliasedValue>("count")?.Value ?? 0);
                    }
                    catch (Exception inner) when (IsAggregateLimit(inner))
                    {
                        row.Count = 50000;
                        row.More = true;
                    }
                    if (row.Count > 0) result.Add(row);
                }
                return result;
            }
        }

        private static bool IsAggregateLimit(Exception ex) =>
            ex.Message.IndexOf("AggregateQueryRecordLimit", StringComparison.OrdinalIgnoreCase) >= 0 || ex.Message.Contains("50000");

        private async void ShowRecordHistory(DataverseEnvironment env)
        {
            var table = _selectedEntity?.LogicalName;
            var input = InputDialog.Prompt(this, $"Audit history – {env.Name}",
                $"Record ID or record URL{(table != null ? $" of a “{table}” record" : " (select a table on the left first, or paste a URL with etn=…)")}:");
            if (string.IsNullOrWhiteSpace(input)) return;

            var etn = System.Text.RegularExpressions.Regex.Match(input, @"etn=([A-Za-z0-9_]+)");
            if (etn.Success) table = etn.Groups[1].Value.ToLowerInvariant();
            var id = System.Text.RegularExpressions.Regex.Match(input, @"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
            if (table == null || !id.Success)
            {
                MessageBox.Show(this, "Please select a table on the left and enter a record ID (GUID) – or paste the record URL.", "Audit history", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            var target = new EntityReference(table, Guid.Parse(id.Value));
            var languages = _languages.ToList();
            List<string[]> rows;
            try
            {
                using (BeginOperation($"[{env.Name}] Reading the audit history …", ContentArea, $"{table} {target.Id}"))
                {
                    rows = await Task.Run(() => RecordHistory(env.Service, target, ColumnNames(env.Service, target.LogicalName, languages)));
                }
            }
            catch (Exception ex)
            {
                _log.Error($"[{env.Name}] Reading the audit history failed: {MetadataHelper.ErrorText(ex)}");
                return;
            }

            using (var dialog = new GridDialog($"Audit history – {table} {target.Id} – {env.Name}",
                       rows.Count == 0 ? "No audit records for this record (auditing off, record new, or records already deleted by retention)."
                                       : $"{rows.Count} change(s), newest first. Values are shown as Dynamics formats them.",
                       new[] { "Changed on", "Changed by", "Action", "Column", "Logical name", "*Old value", "*New value" }, false))
            {
                foreach (var row in rows) dialog.AddRow(row, false, row);
                dialog.AddExportButton($"audit-history-{table}-{target.Id}.csv");
                dialog.AddButton("Close", true, null, true);
                dialog.ShowDialog(this);
            }
        }

        /// <summary>
        /// Column display names of a table: the first of the shown languages that has one, otherwise any language
        /// (some columns only have a name in e.g. English), otherwise empty.
        /// </summary>
        internal sealed class TableColumns
        {
            /// <summary>Logical name → display name (empty if the column has no name in any language).</summary>
            public readonly Dictionary<string, string> Names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            /// <summary>Column number (used in the audit record's attribute mask) → logical name.</summary>
            public readonly Dictionary<int, string> ByNumber = new Dictionary<int, string>();
        }

        internal static TableColumns ColumnNames(IOrganizationService service, string table, IList<int> languages)
        {
            var result = new TableColumns();
            try
            {
                var query = new EntityQueryExpression
                {
                    Criteria = new MetadataFilterExpression(LogicalOperator.And),
                    Properties = new MetadataPropertiesExpression("LogicalName", "Attributes"),
                    AttributeQuery = new AttributeQueryExpression { Properties = new MetadataPropertiesExpression("LogicalName", "DisplayName", "ColumnNumber") }
                };
                query.Criteria.Conditions.Add(new MetadataConditionExpression("LogicalName", MetadataConditionOperator.Equals, table));
                var response = (RetrieveMetadataChangesResponse)service.Execute(new RetrieveMetadataChangesRequest { Query = query });
                foreach (var am in response.EntityMetadata.SelectMany(e => e.Attributes ?? new AttributeMetadata[0]))
                {
                    var labels = MetadataHelper.LabelsOf(am.DisplayName);
                    result.Names[am.LogicalName] = languages.Select(l => labels.TryGetValue(l, out var t) ? t : null)
                        .Concat(labels.Values)
                        .FirstOrDefault(t => !string.IsNullOrWhiteSpace(t)) ?? string.Empty;
                    if (am.ColumnNumber.HasValue && !result.ByNumber.ContainsKey(am.ColumnNumber.Value))
                        result.ByNumber[am.ColumnNumber.Value] = am.LogicalName;
                }
            }
            catch
            {
                // names are only a help – the history still shows the logical names
            }
            return result;
        }

        internal static List<string[]> RecordHistory(IOrganizationService service, EntityReference target, TableColumns columns)
        {
            var response = (Microsoft.Crm.Sdk.Messages.RetrieveRecordChangeHistoryResponse)service.Execute(
                new Microsoft.Crm.Sdk.Messages.RetrieveRecordChangeHistoryRequest { Target = target, PagingInfo = new PagingInfo { Count = 5000, PageNumber = 1 } });
            var details = response.AuditDetailCollection.AuditDetails;
            var masks = AttributeMasks(service, details);

            string Display(string name) => columns.Names.TryGetValue(name, out var n) && n.Length > 0 ? n : name;

            var rows = new List<string[]>();
            foreach (var detail in details)
            {
                var record = detail.AuditRecord;
                var when = record.GetAttributeValue<DateTime>("createdon").ToLocalTime().ToString("g");
                var user = record.GetAttributeValue<EntityReference>("userid")?.Name ?? string.Empty;
                var action = record.FormattedValues.Contains("action") ? record.FormattedValues["action"] : record.GetAttributeValue<OptionSetValue>("action")?.Value.ToString();
                if (detail is Microsoft.Crm.Sdk.Messages.AttributeAuditDetail attributes && (attributes.NewValue != null || attributes.OldValue != null))
                {
                    var names = (attributes.NewValue?.Attributes.Keys ?? Enumerable.Empty<string>())
                        .Union(attributes.OldValue?.Attributes.Keys ?? Enumerable.Empty<string>())
                        .Distinct().OrderBy(n => n);
                    foreach (var name in names)
                    {
                        rows.Add(new[] { when, user, action, Display(name), name, FormatValue(attributes.OldValue, name), FormatValue(attributes.NewValue, name) });
                    }
                    continue;
                }

                // e.g. “Attribute Audit Started/Stopped”: no values, the affected columns are only in the attribute mask (column numbers)
                masks.TryGetValue(record.Id, out var mask);
                if (string.IsNullOrEmpty(mask)) mask = record.GetAttributeValue<string>("attributemask");
                var masked = MaskedColumns(mask, columns);
                if (masked.Count == 0)
                {
                    rows.Add(new[] { when, user, action, string.Empty, string.Empty, string.Empty, string.Empty });
                    continue;
                }
                foreach (var name in masked)
                {
                    rows.Add(new[] { when, user, action, Display(name), name, string.Empty, string.Empty });
                }
            }
            return rows;
        }

        /// <summary>
        /// Attribute masks of audit records that have no old/new values. The change history does not always return
        /// the mask, so it is read with one query for those records.
        /// </summary>
        private static Dictionary<Guid, string> AttributeMasks(IOrganizationService service, IEnumerable<Microsoft.Crm.Sdk.Messages.AuditDetail> details)
        {
            var result = new Dictionary<Guid, string>();
            var missing = details
                .Where(d => !(d is Microsoft.Crm.Sdk.Messages.AttributeAuditDetail a && (a.NewValue != null || a.OldValue != null)))
                .Select(d => d.AuditRecord)
                .Where(r => r != null && r.Id != Guid.Empty && string.IsNullOrEmpty(r.GetAttributeValue<string>("attributemask")))
                .Select(r => r.Id).Distinct().ToList();
            for (var i = 0; i < missing.Count; i += 200)
            {
                try
                {
                    var query = new QueryExpression("audit") { ColumnSet = new ColumnSet("attributemask") };
                    query.Criteria.AddCondition("auditid", ConditionOperator.In, missing.Skip(i).Take(200).Cast<object>().ToArray());
                    foreach (var audit in service.RetrieveMultiple(query).Entities)
                    {
                        result[audit.Id] = audit.GetAttributeValue<string>("attributemask");
                    }
                }
                catch
                {
                    // names are only a help – the row is still shown without a column
                }
            }
            return result;
        }

        /// <summary>Attribute mask “,45,46,” (column numbers) → logical names; unknown numbers as “#45”.</summary>
        internal static List<string> MaskedColumns(string mask, TableColumns columns)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(mask)) return result;
            foreach (var part in mask.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!int.TryParse(part.Trim(), out var number)) continue;
                var name = columns.ByNumber.TryGetValue(number, out var logical) ? logical : "#" + number;
                if (!result.Contains(name)) result.Add(name);
            }
            return result;
        }

        private static string FormatValue(Entity entity, string name)
        {
            if (entity == null || !entity.Contains(name)) return string.Empty;
            if (entity.FormattedValues.Contains(name)) return entity.FormattedValues[name];
            switch (entity[name])
            {
                case null: return string.Empty;
                case EntityReference reference: return reference.Name ?? reference.Id.ToString();
                case OptionSetValue option: return option.Value.ToString();
                case Money money: return money.Value.ToString("N2");
                case DateTime date: return date.ToLocalTime().ToString("g");
                default: return Convert.ToString(entity[name]);
            }
        }

        #endregion

        #region Bulk actions

        private static IEnumerable<AuditRowBase> VisibleItems(DataGridView grid) =>
            grid.Rows.Cast<DataGridViewRow>().Select(r => r.Tag).OfType<AuditRowBase>();

        private void SetAllVisible(DataGridView grid, DataverseEnvironment env, bool value)
        {
            var count = 0;
            foreach (var item in VisibleItems(grid))
            {
                var flag = item.Flag(env);
                if (!flag.Exists || !flag.CanChange || flag.Current == value) continue;
                flag.Current = value;
                flag.Error = null;
                count++;
            }
            RefreshGrids();
            UpdatePendingCount();
            SetStatus($"{count} item(s) {(value ? "enabled" : "disabled")} in {env.Name} (staged).");
        }

        private void RevertVisible(DataGridView grid, DataverseEnvironment env)
        {
            foreach (var item in VisibleItems(grid))
            {
                var flag = item.Flag(env);
                flag.Current = flag.Original;
                flag.Error = null;
            }
            RefreshGrids();
            UpdatePendingCount();
        }

        private void ToggleSelected(DataGridView grid, DataverseEnvironment env)
        {
            if (_busy) return;
            var items = grid.SelectedRows.Cast<DataGridViewRow>().Select(r => r.Tag).OfType<AuditRowBase>().ToList();
            var flags = items.Select(i => i.Flag(env)).Where(f => f.Exists && f.CanChange).ToList();
            if (flags.Count == 0) return;
            var newValue = !flags.All(f => f.Current);
            foreach (var f in flags)
            {
                f.Current = newValue;
                f.Error = null;
            }
            RefreshGrids();
            UpdatePendingCount();
        }

        private async void AlignSelected(DataverseEnvironment source, IList<DataverseEnvironment> targets)
        {
            if (_busy) return;
            var rows = _gridEntities.SelectedRows.Cast<DataGridViewRow>().Select(r => r.Tag).OfType<AuditEntityRow>().ToList();
            if (rows.Count == 0)
            {
                MessageBox.Show(this, "Select one or more tables on the left first (Ctrl/Shift + click).", "Align", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            await LoadAttributesAsync(rows);

            int changed = 0, skipped = 0;
            foreach (var entity in rows)
            {
                var result = Align(entity, source, targets);
                changed += result.changed;
                skipped += result.skipped;
                foreach (var attr in entity.Attributes.Values)
                {
                    result = Align(attr, source, targets);
                    changed += result.changed;
                    skipped += result.skipped;
                }
            }

            RefreshGrids();
            UpdatePendingCount();
            _log.Info($"Align {source.Name} → {string.Join(", ", targets)} ({rows.Count} table(s)): {changed} change(s) staged"
                      + (skipped > 0 ? $", {skipped} skipped (missing in target or locked)" : "")
                      + ". Not saved yet.");
        }

        private static (int changed, int skipped) Align(AuditRowBase item, DataverseEnvironment source, IEnumerable<DataverseEnvironment> targets)
        {
            var src = item.Flag(source);
            if (!src.Exists) return (0, 0);
            int changed = 0, skipped = 0;
            foreach (var target in targets)
            {
                var dst = item.Flag(target);
                if (dst.Exists && dst.Current == src.Current) continue;
                if (!dst.Exists || !dst.CanChange)
                {
                    skipped++;
                    continue;
                }
                dst.Current = src.Current;
                dst.Error = null;
                changed++;
            }
            return (changed, skipped);
        }

        private void DiscardChanges()
        {
            if (_saving) return;
            foreach (var entity in _entities.Values)
            {
                foreach (var f in entity.Flags.Values) { f.Current = f.Original; f.Error = null; }
                foreach (var a in entity.Attributes.Values)
                    foreach (var f in a.Flags.Values) { f.Current = f.Original; f.Error = null; }
            }
            RefreshGrids();
            UpdatePendingCount();
            SetStatus("Changes discarded.");
        }

        #endregion

        #region Saving

        private List<AuditChange> CollectChanges()
        {
            var list = new List<AuditChange>();
            foreach (var entity in _entities.Values)
            {
                foreach (var env in _envs)
                {
                    var f = entity.Flag(env);
                    if (f.IsDirty) list.Add(new AuditChange { Env = env, Entity = entity, Flag = f, NewValue = f.Current, EntityMetadataId = f.MetadataId });
                }
                foreach (var attr in entity.Attributes.Values)
                {
                    foreach (var env in _envs)
                    {
                        var f = attr.Flag(env);
                        if (f.IsDirty) list.Add(new AuditChange { Env = env, Entity = entity, Attribute = attr, Flag = f, NewValue = f.Current, EntityMetadataId = entity.Flag(env).MetadataId, AttributeMetadataId = f.MetadataId });
                    }
                }
            }
            return list;
        }

        private async void SaveChanges()
        {
            if (_saving || _busy) return;
            if (_gridEntities.IsCurrentCellInEditMode) _gridEntities.EndEdit();
            if (_gridFields.IsCurrentCellInEditMode) _gridFields.EndEdit();

            var changes = CollectChanges();
            if (changes.Count == 0)
            {
                SetStatus("Nothing to save.");
                return;
            }

            var publish = _btnPublish.Checked;
            var groups = changes.GroupBy(c => c.Env).ToList();
            var summary = string.Join(Environment.NewLine, groups.Select(g =>
                $"• {g.Key.Name}: {g.Count(c => c.Attribute == null)} table(s), {g.Count(c => c.Attribute != null)} column(s)  →  {g.Count(c => c.NewValue)}× on, {g.Count(c => !c.NewValue)}× off"));
            var prod = groups.Where(g => g.Key.LooksLikeProduction).Select(g => g.Key.Name).ToList();
            var solution = SolutionForSave;
            var primary = _envs.FirstOrDefault(e => e.IsPrimary);
            var text = $"Save these changes?\n\n{summary}"
                       + (prod.Count > 0 ? $"\n\n⚠ Production: {string.Join(", ", prod)}" : "")
                       + (publish ? "\n\nAfterwards only the affected tables are published." : "\n\nNothing will be published.")
                       + (solution != null && groups.Any(g => g.Key.IsPrimary) ? $"\n\nChanged tables/columns in {primary?.Name} are added to the solution “{_scope.Solution.FriendlyName}”." : "")
                       + "\n\nSaving runs in the background (environments in parallel) – you can keep working.";
            if (!Dialogs.Confirm(this, text, "Save auditing", prod.Count > 0)) return;

            // From here on you can keep working: the snapshot below is what gets written,
            // anything you change meanwhile stays yellow and goes with the next save.
            _saving = true;
            foreach (var change in changes)
            {
                change.Flag.SavingValue = change.NewValue;
                change.Flag.Error = null;
            }
            UpdateCommandState();
            RefreshVisuals();

            var total = changes.Count + (publish ? groups.Count : 0);
            int done = 0, failed = 0;
            // coloured strip under the environments: obvious that a save runs, and that you can keep working
            var where = string.Join(", ", groups.Select(g => g.Key.Name));
            var activity = _activity.Begin($"Saving {changes.Count} change(s) in {where} … you can keep working.", true, out var report);
            report($"Saving in {where}: 0 of {total} step(s) … you can keep working.", 0, Math.Max(1, total));

            var progress = new Progress<SaveProgress>(p =>
            {
                p.Apply?.Invoke(); // model updates always on the UI thread
                if (!p.IsStep)
                {
                    _lblStatus.Text = p.Message;
                    report(p.Message, done, Math.Max(1, total));
                    if (p.Success) _log.Info(p.Message); else _log.Error(p.Message);
                    return;
                }
                done++;
                if (!p.Success) failed++;
                _lblStatus.Text = $"Saving {done}/{total} – {p.Message}  (you can keep working)";
                report($"Saving {done} of {total} – {p.Message}   (you can keep working)", done, Math.Max(1, total));
                if (p.Success) _log.Success(p.Message); else _log.Error(p.Message);
                if (!_visualTimer.Enabled) _visualTimer.Start(); // pending count + repaint, coalesced
            });

            var sw = Stopwatch.StartNew();
            _log.Info($"Saving {changes.Count} change(s) in {groups.Count} environment(s) in the background – you can keep working.");
            try
            {
                // a solution exists unmanaged only where it was chosen (main environment) – others are deployed via the solution
                await Task.WhenAll(groups.Select(g => Task.Run(() =>
                    SaveEnvironment(g.Key, g.ToList(), publish, progress, g.Key.IsPrimary ? solution : null, (c, error) => LogChange(c, error, g.Key.IsPrimary ? solution : null)))));
            }
            catch (Exception ex)
            {
                _log.Error("Unexpected error: " + MetadataHelper.ErrorText(ex));
            }
            finally
            {
                // Progress callbacks are posted to the UI thread – let them run first
                await Task.Yield();
                foreach (var change in changes) change.Flag.SavingValue = null;
                _saving = false;
                activity.Dispose();
                RefreshVisuals();
                UpdatePendingCount();
                UpdateCommandState();
                var remaining = CollectChanges().Count;
                var msg = failed == 0
                    ? $"Done: {changes.Count} change(s) saved in {sw.Elapsed.TotalSeconds:0} s."
                    : $"Done with {failed} error(s) – see the log; affected cells are red.";
                if (remaining > 0) msg += $" {remaining} newer change(s) are staged – click Save again.";
                SetStatus(msg);
                if (failed == 0) _log.Success(msg); else _log.Error(msg);
            }
        }

        /// <summary>Updates colours, checkboxes, ≠ markers and tooltips in place – without refilling (keeps what you are doing).</summary>
        private void RefreshVisuals()
        {
            _filling = true;
            try
            {
                foreach (var grid in new[] { _gridEntities, _gridFields })
                {
                    foreach (DataGridViewRow row in grid.Rows) UpdateRowVisuals(grid, row);
                    grid.Invalidate();
                }
            }
            finally
            {
                _filling = false;
            }
        }

        /// <summary>Runs on a background thread. Sequential per environment (metadata lock), environments in parallel.</summary>
        private static void SaveEnvironment(DataverseEnvironment env, List<AuditChange> changes, bool publish, IProgress<SaveProgress> progress,
            string solution, Action<AuditChange, string> onDone)
        {
            // own connection: loading columns of other tables meanwhile is not queued behind the save
            var service = MetadataHelper.ForBackgroundWork(env.Service, out var owned);
            try { SaveEnvironment(env, service, changes, publish, progress, solution, onDone); }
            finally { owned?.Dispose(); }
        }

        private static void SaveEnvironment(DataverseEnvironment env, IOrganizationService service, List<AuditChange> changes, bool publish,
            IProgress<SaveProgress> progress, string solution, Action<AuditChange, string> onDone)
        {
            var touched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var addedToSolution = new HashSet<(int, Guid)>();
            void AddToSolution(int type, Guid id, string what)
            {
                if (solution == null || id == Guid.Empty || !addedToSolution.Add((type, id))) return;
                try
                {
                    Solutions.AddComponent(service, solution, type, id);
                }
                catch (Exception ex)
                {
                    progress.Report(new SaveProgress(false, $"[{env.Name}] Could not add {what} to solution {solution}: {MetadataHelper.ErrorText(ex)}", null, false));
                }
            }
            foreach (var byEntity in changes.GroupBy(c => c.Entity.LogicalName))
            {
                // table before its columns
                foreach (var change in byEntity.OrderBy(c => c.Attribute == null ? 0 : 1))
                {
                    var c = change; // the worker never touches the model – Apply runs on the UI thread
                    try
                    {
                        if (c.Attribute == null)
                            SetEntityAudit(service, c.Entity.LogicalName, c.NewValue);
                        else
                            SetAttributeAudit(service, c.Entity.LogicalName, c.Attribute.LogicalName, c.NewValue);

                        touched.Add(c.Entity.LogicalName);
                        progress.Report(new SaveProgress(true, $"[{env.Name}] {c.Display}: auditing {(c.NewValue ? "enabled" : "disabled")}", () =>
                        {
                            onDone?.Invoke(c, null);
                            c.Flag.Original = c.NewValue;
                            c.Flag.Error = null;
                            c.Flag.SavingValue = null;
                        }));
                        AddToSolution(ComponentType.Entity, c.EntityMetadataId, "table " + c.Entity.LogicalName);
                        if (c.Attribute != null) AddToSolution(ComponentType.Attribute, c.AttributeMetadataId, "column " + c.Display);
                    }
                    catch (Exception ex)
                    {
                        var error = MetadataHelper.ErrorText(ex);
                        progress.Report(new SaveProgress(false, $"[{env.Name}] {c.Display}: {error}", () =>
                        {
                            onDone?.Invoke(c, error);
                            c.Flag.Error = error;
                            c.Flag.SavingValue = null;
                        }));
                    }
                }
            }

            if (!publish) return;
            if (touched.Count == 0)
            {
                progress.Report(new SaveProgress(true, $"[{env.Name}] Nothing to publish."));
                return;
            }
            try
            {
                progress.Report(SaveProgress.Status($"[{env.Name}] Publishing {string.Join(", ", touched)} … (can take a few minutes – you can keep working)"));
                MetadataHelper.Publish(service, touched);
                progress.Report(new SaveProgress(true, $"[{env.Name}] Published: {string.Join(", ", touched)}"));
            }
            catch (Exception ex)
            {
                progress.Report(new SaveProgress(false, $"[{env.Name}] Publishing failed: {MetadataHelper.ErrorText(ex)}"));
            }
        }

        private static void SetEntityAudit(IOrganizationService service, string entity, bool value)
        {
            var metadata = ((RetrieveEntityResponse)service.Execute(new RetrieveEntityRequest
            {
                LogicalName = entity,
                EntityFilters = EntityFilters.Entity,
                RetrieveAsIfPublished = true
            })).EntityMetadata;

            if (metadata.IsAuditEnabled == null) metadata.IsAuditEnabled = new BooleanManagedProperty(value);
            else metadata.IsAuditEnabled.Value = value;

            service.Execute(new UpdateEntityRequest { Entity = metadata, MergeLabels = true });
        }

        private static void SetAttributeAudit(IOrganizationService service, string entity, string attribute, bool value)
        {
            var metadata = ((RetrieveAttributeResponse)service.Execute(new RetrieveAttributeRequest
            {
                EntityLogicalName = entity,
                LogicalName = attribute,
                RetrieveAsIfPublished = true
            })).AttributeMetadata;

            if (metadata.IsAuditEnabled == null) metadata.IsAuditEnabled = new BooleanManagedProperty(value);
            else metadata.IsAuditEnabled.Value = value;

            service.Execute(new UpdateAttributeRequest { EntityName = entity, Attribute = metadata, MergeLabels = true });
        }

        #endregion

        #region Status

        /// <summary>
        /// A running action: status bar + either an overlay over <paramref name="cover"/> (that area waits for it)
        /// or the coloured activity strip under the environments.
        /// </summary>
        private Operation BeginOperation(string message, Control cover = null, string detail = null)
        {
            if (IsDisposed) return new Operation(null, null); // tool closed while something was still running
            _operations++;
            SetStatus(message);
            UpdateCommandState();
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
                    UpdateCommandState();
                });
        }

        private void SetStatus(string text)
        {
            _lblStatus.Text = text;
        }

        private void UpdatePendingCount()
        {
            var count = CollectChanges().Count;
            _btnSave.Text = $"Save ({count})";
            _lblPending.Text = count > 0 ? $"{count} unsaved change(s)" : string.Empty;
            UpdateCommandState();
        }

        private void UpdateCommandState()
        {
            if (_btnSave == null) return;
            var pending = _lblPending.Text.Length > 0;
            _btnLoad.Enabled = !_busy && !_saving;
            _txtFilter.Enabled = !_saving;
            _btnSave.Enabled = !_busy && !_saving && pending;
            _btnDiscard.Enabled = !_saving && pending;
            _ddAlign.Enabled = !_busy && _envs.Count > 1;
            _ddSolution.Enabled = !_saving && !_busy;
            _ddAuditData.Enabled = _envs.Count > 0;
        }

        public override void ClosingPlugin(PluginCloseInfo info)
        {
            if (_saving)
            {
                // never close while writing metadata in the background
                if (!info.Silent) MessageBox.Show(this, "Still saving. Please wait until it has finished.", "Audit Manager", MessageBoxButtons.OK, MessageBoxIcon.Information);
                info.Cancel = true;
                return;
            }
            if (CollectChanges().Count > 0 && !info.Silent)
            {
                // one question instead of ours + XrmToolBox's "Are you sure…"
                info.Cancel = MessageBox.Show(this, "Discard unsaved changes and close?", "Audit Manager",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes;
                return;
            }
            base.ClosingPlugin(info);
        }

        #endregion
    }
}
